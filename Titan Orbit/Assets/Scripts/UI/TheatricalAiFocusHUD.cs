using TitanOrbit.Core;
using TitanOrbit.ECS;
using TitanOrbit.Game;
using TitanOrbit.NetCode;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace TitanOrbit.UI
{
    /// <summary>
    /// Left-edge fleet card shown while idle AI is flying the local hull.
    /// The top five toggles are still only your ship's default program
    /// (<see cref="TheatricalAiFocusState"/> → <see cref="ShipInput.TheatricalFocus"/>).
    /// Under that, each teammate AI ship and your hull can be selected and given a
    /// lasting task. The list refreshes a few times a second. This panel does not
    /// run on a dedicated server.
    /// </summary>
    [DefaultExecutionOrder(66280)]
    public class TheatricalAiFocusHUD : MonoBehaviour
    {
        const float PanelWidth = 236f;
        const float Pad = 6f;
        const float CaptionHeight = 14f;
        const float RowHeight = 22f;
        const float RowGap = 3f;
        const float BoxSize = 10f;
        const float FocusWidth = 34f;
        const float PilotWidth = 46f;
        const int MaxShips = FleetCommandState.MaxShips;

        static readonly string[] RowLabels =
        {
            "ATTACK",
            "MINE",
            "CAPTURE",
            "DEFEND",
            "UPGRADE",
        };

        static readonly TheatricalAiFocus[] RowBits =
        {
            TheatricalAiFocus.Attack,
            TheatricalAiFocus.Mine,
            TheatricalAiFocus.Capture,
            TheatricalAiFocus.Defend,
            TheatricalAiFocus.Upgrade,
        };

        static readonly string[] TaskLabels =
        {
            "MINE",
            "ATTACK",
            "DEFEND",
            "CAPTURE",
            "HOLD",
            "CLEAR",
        };

        static readonly Color FillColor = new Color(0.012f, 0.016f, 0.028f, 0.92f);
        static readonly Color CaptionColor = new Color(0.62f, 0.78f, 0.95f, 0.92f);
        static readonly Color BodyColor = new Color(0.94f, 0.97f, 1f, 1f);
        static readonly Color BodyDim = new Color(0.62f, 0.78f, 0.95f, 0.55f);
        static readonly Color RowIdle = new Color(1f, 1f, 1f, 0.03f);
        static readonly Color RowSelected = new Color(0.04f, 0.10f, 0.20f, 0.94f);
        static readonly Color BoxOn = new Color(0.45f, 0.95f, 1f, 1f);
        static readonly Color BoxOff = new Color(0.62f, 0.78f, 0.95f, 0.28f);
        static readonly Color AccentColor = new Color(0.35f, 0.72f, 0.95f, 0.95f);
        static readonly Color LabelOutline = new Color(0.02f, 0.04f, 0.08f, 0.95f);
        static readonly Color ArmedColor = new Color(0.10f, 0.22f, 0.34f, 0.96f);

        Canvas _canvas;
        RectTransform _panel;
        Image[] _plates;
        Image[] _boxes;
        TextMeshProUGUI[] _labels;
        TextMeshProUGUI _caption;
        TextMeshProUGUI _youAuto;
        TextMeshProUGUI _shipsCaption;
        RectTransform[] _shipRows;
        Image[] _shipPlates;
        TextMeshProUGUI[] _shipNames;
        TextMeshProUGUI[] _shipTasks;
        Image[] _shipFocusPlates;
        GameObject[] _shipPilotGo;
        Image[] _taskPlates;
        TextMeshProUGUI _hint;
        Button _allButton;
        byte _painted = 255;
        int _laidOutCount = -1;
        bool _built;
        readonly int[] _shownId = new int[MaxShips];
        readonly byte[] _shownTask = new byte[MaxShips];
        readonly byte[] _shownFlags = new byte[MaxShips];
        string _hintText = "";

        /// <summary>[UNITY] Creates the card once after the first scene load. Dedicated servers skip it.</summary>
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
        static void EnsureExists()
        {
            if (!TitanOrbitDedicatedServerAutoBoot.ShouldRunClientPresentation())
                return;
            if (FindFirstObjectByType<TheatricalAiFocusHUD>() != null)
                return;

            var go = new GameObject(nameof(TheatricalAiFocusHUD));
            DontDestroyOnLoad(go);
            go.AddComponent<TheatricalAiFocusHUD>();
        }

        /// <summary>Builds the card hidden. LateUpdate shows it only during idle AI mode.</summary>
        void Awake()
        {
            BuildUi();
            SetVisible(false);
        }

        /// <summary>
        /// Shows the card while the living idle AI view is up. An expanded minimap hides
        /// the card but does not drop the selection. Leaving AI mode does.
        /// A click on empty glass does not shoot — autopilot sends no fire.
        /// </summary>
        void LateUpdate()
        {
            // The program grid lives on the leaderboard now. Keep this card hidden so
            // the old task buttons do not sit on top of the cinematic or the free look.
            if (_panel != null && _panel.gameObject.activeSelf)
                _panel.gameObject.SetActive(false);
        }

        void SetVisible(bool visible)
        {
            if (_canvas != null)
                _canvas.enabled = true;
            if (_panel != null && _panel.gameObject.activeSelf != visible)
                _panel.gameObject.SetActive(visible);
        }

        /// <summary>
        /// Flips one job on your hull only. The last remaining job stays on.
        /// The input bridge copies the mask onto the next command.
        /// </summary>
        void OnToggle(TheatricalAiFocus bit)
        {
            TheatricalAiFocusState.Toggle(bit);
            Paint(TheatricalAiFocusState.Current);
        }

        void OnSelectRow(int index)
        {
            if (index < 0 || index >= FleetCommandState.RosterCount)
                return;
            FleetCommandState.ToggleSelected(FleetCommandState.Roster[index].NetworkId);
            PaintShips();
        }

        void OnFocusRow(int index)
        {
            if (index < 0 || index >= FleetCommandState.RosterCount)
                return;
            FleetCommandState.ToggleFocus(FleetCommandState.Roster[index].NetworkId);
            PaintShips();
        }

        void OnPilot()
        {
            FleetCommandState.RequestPilot();
        }

        void OnTask(int index)
        {
            switch (index)
            {
                case 0: FleetCommandState.Arm(FleetCommandState.TaskArm.Mine); break;
                case 1: FleetCommandState.Arm(FleetCommandState.TaskArm.Attack); break;
                case 2: FleetCommandState.Arm(FleetCommandState.TaskArm.Defend); break;
                case 3: FleetCommandState.Arm(FleetCommandState.TaskArm.Capture); break;
                case 4: FleetCommandState.IssueHold(); break;
                case 5: FleetCommandState.IssueClear(); break;
            }

            PaintTasks();
        }

        void Paint(TheatricalAiFocus mask)
        {
            byte bits = (byte)mask;
            if (_painted == bits || _plates == null)
                return;
            _painted = bits;

            for (int i = 0; i < RowBits.Length; i++)
            {
                bool on = (mask & RowBits[i]) == RowBits[i];
                if (_plates[i] != null)
                    _plates[i].color = on ? RowSelected : RowIdle;
                if (_boxes[i] != null)
                    _boxes[i].color = on ? BoxOn : BoxOff;
                if (_labels[i] != null)
                    _labels[i].color = on ? BodyColor : BodyDim;
            }
        }

        void PaintShips()
        {
            int count = FleetCommandState.RosterCount;
            for (int i = 0; i < MaxShips; i++)
            {
                bool live = i < count;
                if (_shipRows[i] != null && _shipRows[i].gameObject.activeSelf != live)
                    _shipRows[i].gameObject.SetActive(live);
                if (!live)
                    continue;

                var slot = FleetCommandState.Roster[i];
                bool selected = FleetCommandState.IsSelected(slot.NetworkId);
                bool focused = FleetCommandState.FocusNetworkId == slot.NetworkId;
                byte flags = (byte)((selected ? 1 : 0) | (focused ? 2 : 0) | (slot.IsLocal != 0 ? 4 : 0));
                bool changed = _shownId[i] != slot.NetworkId || _shownTask[i] != slot.Task || _shownFlags[i] != flags;
                _shownId[i] = slot.NetworkId;
                _shownTask[i] = slot.Task;
                _shownFlags[i] = flags;
                if (_shipPlates[i] != null)
                    _shipPlates[i].color = selected ? RowSelected : RowIdle;
                if (changed && _shipNames[i] != null)
                    _shipNames[i].text = ShipName(slot);
                if (changed && _shipTasks[i] != null)
                    _shipTasks[i].text = TaskName(slot.Task);
                if (_shipFocusPlates[i] != null)
                    _shipFocusPlates[i].color = focused ? ArmedColor : RowIdle;

                bool local = slot.IsLocal != 0;
                if (_shipPilotGo[i] != null && _shipPilotGo[i].activeSelf != local)
                    _shipPilotGo[i].SetActive(local);
            }
        }

        void PaintTasks()
        {
            var armed = FleetCommandState.Armed;
            for (int i = 0; i < _taskPlates.Length; i++)
            {
                if (_taskPlates[i] == null)
                    continue;
                bool on = (i == 0 && armed == FleetCommandState.TaskArm.Mine)
                          || (i == 1 && armed == FleetCommandState.TaskArm.Attack)
                          || (i == 2 && armed == FleetCommandState.TaskArm.Defend)
                          || (i == 3 && armed == FleetCommandState.TaskArm.Capture);
                _taskPlates[i].color = on ? ArmedColor : RowIdle;
            }

            if (_hint == null)
                return;
            string hint = armed != FleetCommandState.TaskArm.None
                ? "CLICK A TARGET"
                : FleetCommandState.SelectedCount <= 0
                    ? "SELECT A SHIP"
                    : "CHOOSE A TASK";
            if (_hintText == hint)
                return;
            _hintText = hint;
            _hint.text = hint;
        }

        /// <summary>
        /// Places the rows for the current roster size. Skips the write when the
        /// count has not changed, so a quiet AI frame does not move the glass.
        /// </summary>
        void Layout(int shipCount)
        {
            if (shipCount < 0)
                shipCount = 0;
            if (shipCount > MaxShips)
                shipCount = MaxShips;
            if (_laidOutCount == shipCount)
                return;
            _laidOutCount = shipCount;

            float width = PanelWidth - Pad * 2f;
            float y = -(Pad + CaptionHeight + 2f);
            Place(_youAuto.rectTransform, Pad, y, width, CaptionHeight);
            y -= CaptionHeight + 2f;

            for (int i = 0; i < RowBits.Length; i++)
            {
                Place(_plates[i].rectTransform, Pad, y, width, RowHeight);
                y -= RowHeight + RowGap;
            }

            y -= 2f;
            Place(_shipsCaption.rectTransform, Pad, y, width, CaptionHeight);
            y -= CaptionHeight + 2f;

            for (int i = 0; i < MaxShips; i++)
            {
                if (i >= shipCount)
                    continue;
                Place(_shipRows[i], Pad, y, width, RowHeight);
                y -= RowHeight + RowGap;
            }

            Place(_allButton.GetComponent<RectTransform>(), Pad, y, width, RowHeight);
            y -= RowHeight + RowGap + 2f;

            float taskW = (width - RowGap * 2f) / 3f;
            for (int i = 0; i < TaskLabels.Length; i++)
            {
                int col = i % 3;
                int row = i / 3;
                float x = Pad + col * (taskW + RowGap);
                float ty = y - row * (RowHeight + RowGap);
                Place(_taskPlates[i].rectTransform, x, ty, taskW, RowHeight);
            }

            y -= 2f * (RowHeight + RowGap);
            Place(_hint.rectTransform, Pad, y, width, CaptionHeight);
            y -= CaptionHeight + Pad;

            _panel.sizeDelta = new Vector2(PanelWidth, -y);
        }

        static void Place(RectTransform rt, float x, float y, float width, float height)
        {
            if (rt == null)
                return;
            rt.anchorMin = new Vector2(0f, 1f);
            rt.anchorMax = new Vector2(0f, 1f);
            rt.pivot = new Vector2(0f, 1f);
            rt.anchoredPosition = new Vector2(x, y);
            rt.sizeDelta = new Vector2(width, height);
        }

        void BuildUi()
        {
            _canvas = gameObject.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _canvas.sortingOrder = 82;
            var scaler = gameObject.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.matchWidthOrHeight = 0.5f;
            gameObject.AddComponent<GraphicRaycaster>();

            var panelGo = new GameObject("Panel", typeof(RectTransform), typeof(Image));
            panelGo.transform.SetParent(transform, false);
            _panel = panelGo.GetComponent<RectTransform>();
            _panel.anchorMin = new Vector2(0f, 0.5f);
            _panel.anchorMax = new Vector2(0f, 0.5f);
            _panel.pivot = new Vector2(0f, 0.5f);
            _panel.anchoredPosition = new Vector2(16f, 0f);
            _panel.sizeDelta = new Vector2(PanelWidth, 320f);
            var panelImage = panelGo.GetComponent<Image>();
            panelImage.color = FillColor;
            panelImage.raycastTarget = true;

            var accentGo = new GameObject("Accent", typeof(RectTransform), typeof(Image));
            accentGo.transform.SetParent(_panel, false);
            var accentRt = accentGo.GetComponent<RectTransform>();
            accentRt.anchorMin = new Vector2(0f, 0f);
            accentRt.anchorMax = new Vector2(0f, 1f);
            accentRt.pivot = new Vector2(0f, 0.5f);
            accentRt.sizeDelta = new Vector2(3f, 0f);
            accentGo.GetComponent<Image>().color = AccentColor;
            accentGo.GetComponent<Image>().raycastTarget = false;

            _caption = CreateLabel(_panel, "Caption", "FLEET", 11f, CaptionColor, TextAlignmentOptions.Left);
            Place(_caption.rectTransform, Pad, -Pad, PanelWidth - Pad * 2f, CaptionHeight);
            _caption.characterSpacing = 1.1f;

            _youAuto = CreateLabel(_panel, "YouAuto", "YOU AUTO", 9f, CaptionColor, TextAlignmentOptions.Left);
            _youAuto.characterSpacing = 0.8f;

            int toggles = RowBits.Length;
            _plates = new Image[toggles];
            _boxes = new Image[toggles];
            _labels = new TextMeshProUGUI[toggles];
            for (int i = 0; i < toggles; i++)
            {
                TheatricalAiFocus bit = RowBits[i];
                var rowGo = new GameObject(RowLabels[i], typeof(RectTransform), typeof(Image), typeof(Button));
                rowGo.transform.SetParent(_panel, false);
                var plate = rowGo.GetComponent<Image>();
                plate.color = RowIdle;
                _plates[i] = plate;
                var button = rowGo.GetComponent<Button>();
                button.transition = Selectable.Transition.None;
                button.onClick.AddListener(() => OnToggle(bit));

                var boxGo = new GameObject("Box", typeof(RectTransform), typeof(Image));
                boxGo.transform.SetParent(rowGo.transform, false);
                var boxRt = boxGo.GetComponent<RectTransform>();
                boxRt.anchorMin = new Vector2(0f, 0.5f);
                boxRt.anchorMax = new Vector2(0f, 0.5f);
                boxRt.pivot = new Vector2(0f, 0.5f);
                boxRt.anchoredPosition = new Vector2(6f, 0f);
                boxRt.sizeDelta = new Vector2(BoxSize, BoxSize);
                var box = boxGo.GetComponent<Image>();
                box.color = BoxOff;
                box.raycastTarget = false;
                _boxes[i] = box;

                var label = CreateLabel(rowGo.transform, "Label", RowLabels[i], 10f, BodyDim, TextAlignmentOptions.Left);
                var labelRt = label.rectTransform;
                labelRt.anchorMin = Vector2.zero;
                labelRt.anchorMax = Vector2.one;
                labelRt.offsetMin = new Vector2(20f, 0f);
                labelRt.offsetMax = new Vector2(-4f, 0f);
                label.characterSpacing = 0.6f;
                _labels[i] = label;
            }

            _shipsCaption = CreateLabel(_panel, "Ships", "SHIPS", 9f, CaptionColor, TextAlignmentOptions.Left);
            _shipsCaption.characterSpacing = 0.8f;

            _shipRows = new RectTransform[MaxShips];
            _shipPlates = new Image[MaxShips];
            _shipNames = new TextMeshProUGUI[MaxShips];
            _shipTasks = new TextMeshProUGUI[MaxShips];
            _shipFocusPlates = new Image[MaxShips];
            _shipPilotGo = new GameObject[MaxShips];
            for (int i = 0; i < MaxShips; i++)
                BuildShipRow(i);

            _allButton = CreateTextButton(_panel, "ALL", OnSelectAll);
            _taskPlates = new Image[TaskLabels.Length];
            for (int i = 0; i < TaskLabels.Length; i++)
            {
                int index = i;
                var button = CreateTextButton(_panel, TaskLabels[i], () => OnTask(index));
                _taskPlates[i] = button.GetComponent<Image>();
            }

            _hint = CreateLabel(_panel, "Hint", "SELECT A SHIP", 9f, BodyDim, TextAlignmentOptions.Left);
            _hint.characterSpacing = 0.6f;

            _built = true;
            Paint(TheatricalAiFocusState.Current);
            Layout(0);
        }

        void BuildShipRow(int index)
        {
            var rowGo = new GameObject("Ship" + index, typeof(RectTransform));
            rowGo.transform.SetParent(_panel, false);
            _shipRows[index] = rowGo.GetComponent<RectTransform>();

            float selectW = PanelWidth - Pad * 2f - FocusWidth - PilotWidth - 4f;
            var select = CreateTextButton(rowGo.transform, "YOU", () => OnSelectRow(index));
            var selectRt = select.GetComponent<RectTransform>();
            selectRt.anchorMin = new Vector2(0f, 0f);
            selectRt.anchorMax = new Vector2(0f, 1f);
            selectRt.pivot = new Vector2(0f, 0.5f);
            selectRt.anchoredPosition = Vector2.zero;
            selectRt.sizeDelta = new Vector2(selectW, 0f);
            _shipPlates[index] = select.GetComponent<Image>();

            _shipNames[index] = select.GetComponentInChildren<TextMeshProUGUI>();
            var nameRt = _shipNames[index].rectTransform;
            nameRt.offsetMax = new Vector2(-52f, 0f);
            _shipNames[index].alignment = TextAlignmentOptions.Left;

            _shipTasks[index] = CreateLabel(select.transform, "Task", "AUTO", 9f, BodyDim, TextAlignmentOptions.Right);
            var taskRt = _shipTasks[index].rectTransform;
            taskRt.anchorMin = Vector2.zero;
            taskRt.anchorMax = Vector2.one;
            taskRt.offsetMin = new Vector2(selectW - 56f, 0f);
            taskRt.offsetMax = new Vector2(-2f, 0f);

            var focus = CreateTextButton(rowGo.transform, "FOC", () => OnFocusRow(index));
            var focusRt = focus.GetComponent<RectTransform>();
            focusRt.anchorMin = new Vector2(0f, 0f);
            focusRt.anchorMax = new Vector2(0f, 1f);
            focusRt.pivot = new Vector2(0f, 0.5f);
            focusRt.anchoredPosition = new Vector2(selectW + 2f, 0f);
            focusRt.sizeDelta = new Vector2(FocusWidth, 0f);
            _shipFocusPlates[index] = focus.GetComponent<Image>();

            var pilot = CreateTextButton(rowGo.transform, "PILOT", OnPilot);
            var pilotRt = pilot.GetComponent<RectTransform>();
            pilotRt.anchorMin = new Vector2(0f, 0f);
            pilotRt.anchorMax = new Vector2(0f, 1f);
            pilotRt.pivot = new Vector2(0f, 0.5f);
            pilotRt.anchoredPosition = new Vector2(selectW + FocusWidth + 4f, 0f);
            pilotRt.sizeDelta = new Vector2(PilotWidth, 0f);
            _shipPilotGo[index] = pilot.gameObject;
            _shipPilotGo[index].SetActive(false);
            rowGo.SetActive(false);
        }

        void OnSelectAll()
        {
            FleetCommandState.SelectAll();
            PaintShips();
        }

        static string ShipName(in FleetCommandState.ShipSlot slot)
        {
            if (slot.IsLocal != 0)
                return "YOU";
            if (!BotShipIds.IsBot(slot.NetworkId))
                return "SHIP";
            int slotIndex = (slot.NetworkId - BotShipIds.First) % BotShipIds.MaxPerTeam;
            return "AI " + (slotIndex + 1).ToString();
        }

        static string TaskName(byte task)
        {
            switch ((BotTaskKind)task)
            {
                case BotTaskKind.Mine: return "MINE";
                case BotTaskKind.Deposit: return "BANK";
                case BotTaskKind.Upgrade: return "UPGRADE";
                case BotTaskKind.LoadTroops:
                case BotTaskKind.UnloadTroops:
                case BotTaskKind.Transport: return "CAPTURE";
                case BotTaskKind.Attack: return "ATTACK";
                case BotTaskKind.Defend: return "DEFEND";
                case BotTaskKind.Follow: return "FOLLOW";
                case BotTaskKind.Hold: return "HOLD";
                case BotTaskKind.Advance: return "MOVE";
                case BotTaskKind.Collect: return "SCOOP";
                default: return "AUTO";
            }
        }

        Button CreateTextButton(Transform parent, string text, UnityEngine.Events.UnityAction click)
        {
            var go = new GameObject(text, typeof(RectTransform), typeof(Image), typeof(Button));
            go.transform.SetParent(parent, false);
            var image = go.GetComponent<Image>();
            image.color = RowIdle;
            var button = go.GetComponent<Button>();
            button.transition = Selectable.Transition.None;
            button.onClick.AddListener(click);
            var label = CreateLabel(go.transform, "Label", text, 10f, BodyColor, TextAlignmentOptions.Center);
            var rt = label.rectTransform;
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = Vector2.zero;
            rt.offsetMax = Vector2.zero;
            label.characterSpacing = 0.4f;
            return button;
        }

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
            tmp.outlineWidth = 0.18f;
            tmp.outlineColor = LabelOutline;
            TMP_FontAsset font = Resources.Load<TMP_FontAsset>("Rajdhani-SemiBold SDF");
            if (font != null)
                tmp.font = font;
            return tmp;
        }
    }
}

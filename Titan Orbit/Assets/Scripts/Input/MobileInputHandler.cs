using System.Collections.Generic;
using TitanOrbit.Shared;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;

namespace TitanOrbit.Input
{
    /// <summary>
    /// Phone / Force-Mobile flight input. A floating stick on the left aims the hull
    /// (drag direction) and thrusts when the finger leaves the ring. A dedicated FIRE
    /// hold button shoots. OVERDRIVE and ROCKET are on-screen holds / taps.
    /// Feeds <see cref="PlayerInputHandler"/> — it does not write ECS or move the ship.
    /// Client only. Runs at execution order −10100 so this frame's touch is ready
    /// before <see cref="PlayerInputHandler"/> (−10050) and <c>ShipInputBridge</c> (−10000).
    /// </summary>
    [DefaultExecutionOrder(-10100)]
    public class MobileInputHandler : MonoBehaviour, IPointerDownHandler, IPointerUpHandler, IDragHandler
    {
        /// <summary>Scene singleton. Prefer <see cref="Resolve"/> so desktop frames stay cheap.</summary>
        public static MobileInputHandler Instance { get; private set; }

        /// <summary>
        /// When true, stick + FIRE run in the Editor Game view (Force Mobile).
        /// Set by <c>MobileControls</c>.
        /// </summary>
        public static bool ForceTouchSteer { get; private set; }

        /// <summary>Turns Editor mouse-as-finger sampling on or off.</summary>
        public static void SetForceTouchSteer(bool value) => ForceTouchSteer = value;

        [Header("References")]
        [Tooltip("FIRE hold rect. Touches here do not plant the stick.")]
        [SerializeField] private RectTransform shootButtonArea;
        [Tooltip("Rects that must not plant the stick (FIRE, BRAKES, BOOST, ROCKET).")]
        [SerializeField] private RectTransform[] shootZoneExclusions;
        [SerializeField] private RectTransform joystickBackground;
        [SerializeField] private RectTransform joystickHandle;
        [SerializeField] private float joystickRadius = 72f;

        [Header("Left-half floating stick")]
        [Tooltip("Fraction of screen width [0,1] treated as the left stick half.")]
        [SerializeField, Range(0.25f, 0.85f)] private float leftScreenPortion = 0.45f;
        [Tooltip("Ignore tiny jitter from the plant point, as a fraction of the short screen side.")]
        [SerializeField, Range(0.005f, 0.05f)] private float microDragDeadzoneShortSide = 0.012f;
        [Tooltip("Thrust ring radius as a fraction of the short screen side (about 18–22%).")]
        [SerializeField, Range(0.12f, 0.30f)] private float thrustRingShortSideFraction = 0.20f;

        /// <summary>Normalized stick vector (x right, y up) after the micro deadzone.</summary>
        private Vector2 joystickInput;
        /// <summary>Legacy pointer-drag joystick path; unused when the background rect is null.</summary>
        private bool isJoystickActive;
        /// <summary>True while FIRE is held (button relay and/or Editor right-half click).</summary>
        private bool shootButtonHeld;
        /// <summary>Hold state from <c>MobileShootHoldRelay</c> on the FIRE button.</summary>
        private bool relayShootHeld;
        /// <summary>Hold state from the on-screen OVERDRIVE / BOOST button.</summary>
        private bool overdriveHeld;
        /// <summary>True for one consume after the ROCKET button is tapped.</summary>
        private bool rocketTapLatched;
        /// <summary>True after <see cref="Initialize"/> — PlayerInputHandler then uses this path.</summary>
        private bool touchUiActive;
        /// <summary>
        /// False on the menus and loading screens, where the stick and buttons are hidden.
        /// Touches there must not plant an invisible stick or hold FIRE.
        /// </summary>
        private bool controlsShown;
        /// <summary>Canvas used for Screen Space Camera rect tests. Overlay canvases use a null camera.</summary>
        private Canvas rootCanvas;

        /// <summary>Finger id that owns the floating stick. −1 = none.</summary>
        private int anchorFingerId = -1;
        /// <summary>Screen pixel where the stick planted (bottom-left origin).</summary>
        private Vector2 anchorScreen;
        /// <summary>Finger minus plant, in screen pixels.</summary>
        private Vector2 leftDragDeltaScreen;
        /// <summary>Length of <see cref="leftDragDeltaScreen"/>.</summary>
        private float leftDragDistancePixels;
        /// <summary>True while a left-half finger owns the stick.</summary>
        private bool leftAnchorActive;

        /// <summary>Reused UI raycast list so stick-plant tests do not allocate each press.</summary>
        private readonly List<RaycastResult> _uiRaycastHits = new List<RaycastResult>(8);
        /// <summary>Reused pointer payload for the stick-plant UI test.</summary>
        private PointerEventData _uiPointerEventData;

        /// <summary>Scratch list of live touches this frame (legacy + Input System).</summary>
        private static readonly List<TouchInfo> s_touches = new List<TouchInfo>(8);

        /// <summary>Normalized stick after deadzone. Zero when the stick is idle.</summary>
        public Vector2 JoystickInput => joystickInput;
        /// <summary>True while FIRE should shoot this frame.</summary>
        public bool ShootButtonPressed => shootButtonHeld;
        /// <summary>True while the BOOST / OVERDRIVE button is held.</summary>
        public bool OverdriveHeld => overdriveHeld;
        /// <summary>True after Initialize; desktop play leaves this false.</summary>
        public bool TouchUiActive => touchUiActive;
        /// <summary>Same as left screen portion: x ≥ Screen.width × this is the right side.</summary>
        public float RightScreenSplit => leftScreenPortion;

        /// <summary>True while a finger owns the floating stick.</summary>
        public bool LeftAnchorActive => leftAnchorActive;
        /// <summary>Stick drag in screen pixels.</summary>
        public Vector2 LeftDragDeltaScreen => leftDragDeltaScreen;
        /// <summary>Stick drag length in screen pixels.</summary>
        public float LeftDragDistancePixels => leftDragDistancePixels;
        /// <summary>True when drag is far enough to apply thrust (outside the ring).</summary>
        public bool LeftThrustFromAnchor => leftAnchorActive && leftDragDistancePixels >= ThrustRingRadiusPx;
        /// <summary>True when drag is enough to aim / rotate (past the micro deadzone).</summary>
        public bool LeftRotationFromAnchor => leftAnchorActive && leftDragDistancePixels >= MicroDeadzonePx;

        /// <summary>Screen-space plant point for the stick visual (pixels, bottom-left origin).</summary>
        public Vector2 SteerAnchorScreenPx => anchorScreen;
        /// <summary>Current finger position in screen pixels (plant + drag).</summary>
        public Vector2 SteerFingerScreenPx => anchorScreen + leftDragDeltaScreen;
        /// <summary>Radius in pixels at which thrust engages; used by the UI ring.</summary>
        public float SteerThrustRingRadiusPx => ThrustRingRadiusPx;
        /// <summary>Micro deadzone radius in pixels for rotation start.</summary>
        public float SteerMicroDeadzonePx => MicroDeadzonePx;

        /// <summary>Short screen side in pixels — stick sizes scale from this, not a fixed 168 px.</summary>
        static float ShortSidePx => Mathf.Max(1f, Mathf.Min(Screen.width, Screen.height));

        /// <summary>Live thrust-ring radius from the short-side fraction.</summary>
        float ThrustRingRadiusPx => ShortSidePx * thrustRingShortSideFraction;

        /// <summary>Live micro deadzone from the short-side fraction, at least 8 px.</summary>
        float MicroDeadzonePx => Mathf.Max(8f, ShortSidePx * microDragDeadzoneShortSide);

        /// <summary>
        /// Returns the handler only when the touch HUD is live.
        /// Avoids FindObjectsByType — that used to cost several milliseconds per frame on desktop.
        /// </summary>
        public static MobileInputHandler Resolve()
        {
            // --- Resolve value ---
            var inst = Instance;
            if (inst != null && inst.isActiveAndEnabled && inst.touchUiActive)
                return inst;
            return null;
        }

        /// <summary>[UNITY] Registers the singleton as soon as the object wakes.</summary>
        private void Awake()
        {
            RegisterSingleton();
        }

        /// <summary>[UNITY] Clears the singleton if this instance owned it.</summary>
        private void OnDestroy()
        {
            if (Instance == this)
                Instance = null;
        }

        /// <summary>
        /// Called from <c>MobileControls</c> after the FIRE button and exclusion rects exist.
        /// Turns on <see cref="TouchUiActive"/> so <see cref="PlayerInputHandler"/> reads this path.
        /// </summary>
        public void Initialize(RectTransform shootRect, RectTransform joyBackground, RectTransform joyHandle, float legacyJoystickRadius, RectTransform[] shootExclusions = null)
        {
            // --- Wire rects ---
            shootButtonArea = shootRect;
            if (shootExclusions != null)
                shootZoneExclusions = shootExclusions;
            joystickBackground = joyBackground;
            joystickHandle = joyHandle;
            if (legacyJoystickRadius > 1f)
                joystickRadius = legacyJoystickRadius;
            touchUiActive = true;
            if (shootButtonArea != null)
                rootCanvas = shootButtonArea.GetComponentInParent<Canvas>();
            else if (joystickBackground != null)
                rootCanvas = joystickBackground.GetComponentInParent<Canvas>();
            RegisterSingleton();
        }

        /// <summary>Assign canvas root used for camera resolution when no shoot rect.</summary>
        public void SetRootCanvasForUiTests(Canvas canvas)
        {
            if (canvas != null)
                rootCanvas = canvas;
        }

        /// <summary>Keeps one live handler. A duplicate component destroys itself.</summary>
        private void RegisterSingleton()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(this);
                return;
            }
            Instance = this;
        }

        /// <summary>
        /// <c>MobileControls</c> calls this when the match HUD appears or goes away.
        /// Hiding lets go of everything, so no thumb stays held into the next match.
        /// </summary>
        /// <param name="shown">True while the stick and buttons are part of the screen.</param>
        public void SetControlsShown(bool shown)
        {
            if (controlsShown == shown)
                return;
            controlsShown = shown;
            if (shown)
                return;

            ClearLeftAnchor();
            ClearJoystickVisual();
            isJoystickActive = false;
            shootButtonHeld = false;
            relayShootHeld = false;
            overdriveHeld = false;
            rocketTapLatched = false;
        }

        /// <summary>FIRE button pointer down/up. Merged with Editor right-half click.</summary>
        public void SetShootHeld(bool held) => relayShootHeld = held;

        /// <summary>BOOST / OVERDRIVE button pointer down/up.</summary>
        public void SetOverdriveHeld(bool held) => overdriveHeld = held;

        /// <summary>ROCKET / MINE tap. <see cref="ConsumeRocketTap"/> clears it once.</summary>
        public void NotifyRocketTapped() => rocketTapLatched = true;

        /// <summary>
        /// True once per ROCKET tap. <see cref="PlayerInputHandler"/> calls this in Update
        /// so the same tap cannot fire twice.
        /// </summary>
        public bool ConsumeRocketTap()
        {
            if (!rocketTapLatched)
                return false;
            rocketTapLatched = false;
            return true;
        }

        /// <summary>Camera for pointer-event rect tests. Overlay canvases return null.</summary>
        private UnityEngine.Camera GetUiEventCamera(PointerEventData eventData)
        {
            if (eventData != null && eventData.pressEventCamera != null)
                return eventData.pressEventCamera;
            if (eventData != null && eventData.enterEventCamera != null)
                return eventData.enterEventCamera;
            return GetUiCameraForRectTests();
        }

        /// <summary>World camera for this canvas, or null when the canvas is Screen Space Overlay.</summary>
        private UnityEngine.Camera GetUiCameraForRectTests()
        {
            if (rootCanvas == null && shootButtonArea != null)
                rootCanvas = shootButtonArea.GetComponentInParent<Canvas>();
            if (rootCanvas == null && joystickBackground != null)
                rootCanvas = joystickBackground.GetComponentInParent<Canvas>();
            if (rootCanvas == null)
                return null;

            if (rootCanvas.renderMode == RenderMode.ScreenSpaceOverlay)
                return null;
            if (rootCanvas.renderMode == RenderMode.ScreenSpaceCamera || rootCanvas.renderMode == RenderMode.WorldSpace)
                return rootCanvas.worldCamera != null ? rootCanvas.worldCamera : UnityEngine.Camera.main;
            return null;
        }

        /// <summary>True when the screen point sits inside the rect (overlay or camera canvas).</summary>
        private bool ScreenPointInRect(RectTransform rect, Vector2 screenPoint)
        {
            if (rect == null) return false;
            UnityEngine.Camera cam = GetUiCameraForRectTests();
            if (RectTransformUtility.RectangleContainsScreenPoint(rect, screenPoint, null))
                return true;
            if (cam != null && RectTransformUtility.RectangleContainsScreenPoint(rect, screenPoint, cam))
                return true;
            return false;
        }

        /// <summary>True when the point is on FIRE / BRAKES / BOOST / ROCKET so the stick must not plant.</summary>
        private bool IsInControlExclusion(Vector2 screenPoint)
        {
            if (shootButtonArea != null && ScreenPointInRect(shootButtonArea, screenPoint))
                return true;
            if (shootZoneExclusions == null) return false;
            for (int i = 0; i < shootZoneExclusions.Length; i++)
            {
                if (shootZoneExclusions[i] != null && ScreenPointInRect(shootZoneExclusions[i], screenPoint))
                    return true;
            }
            return false;
        }

        /// <summary>Legacy EventSystem path — only used if a joystick background is assigned.</summary>
        public void OnPointerDown(PointerEventData eventData)
        {
            if (joystickBackground == null) return;
            isJoystickActive = true;
            UpdateJoystick(eventData);
        }

        /// <summary>Legacy EventSystem drag for an assigned joystick background.</summary>
        public void OnDrag(PointerEventData eventData)
        {
            if (isJoystickActive)
                UpdateJoystick(eventData);
        }

        /// <summary>Legacy EventSystem pointer up.</summary>
        public void OnPointerUp(PointerEventData eventData)
        {
            if (!isJoystickActive) return;
            isJoystickActive = false;
            if (!TitanOrbitTouchPlay.IsActive && !ForceTouchSteer)
                ClearJoystickVisual();
        }

        /// <summary>
        /// Samples touches (and Editor mouse) before PlayerInputHandler reads this frame.
        /// Skips when the touch HUD is off so desktop play stays on mouse aim, and on the
        /// menus, where the controls are hidden.
        /// </summary>
        private void Update()
        {
            // --- Gate ---
            if (!touchUiActive || !controlsShown)
                return;
            if (!(TitanOrbitTouchPlay.IsActive || ForceTouchSteer))
                return;

            ApplyPhysicalTouchState();
        }

        /// <summary>One packed touch sample. Finger id stays stable for the stick owner.</summary>
        private struct TouchInfo
        {
            public int fingerId;
            public Vector2 position;
            public UnityEngine.TouchPhase phase;
        }

        /// <summary>
        /// Reads every live finger, updates FIRE, and drives the floating stick.
        /// Editor Force Mobile injects the mouse as finger 0.
        /// </summary>
        private void GatherActiveTouchesDetailed()
        {
            // --- Collect legacy touch API ---
            s_touches.Clear();
            int legacy = UnityEngine.Input.touchCount;
            for (int i = 0; i < legacy; i++)
            {
                UnityEngine.Touch t = UnityEngine.Input.GetTouch(i);
                s_touches.Add(new TouchInfo
                {
                    fingerId = t.fingerId,
                    position = t.position,
                    phase = t.phase
                });
            }

            // --- Input System fallback (some WebGL / Editor devices skip the legacy API) ---
            if (s_touches.Count == 0 && Touchscreen.current != null)
            {
                Touchscreen ts = Touchscreen.current;
                var touches = ts.touches;
                for (int i = 0; i < touches.Count; i++)
                {
                    var touch = touches[i];
                    bool pressed = touch.press.isPressed;
                    bool releasedThisFrame = touch.press.wasReleasedThisFrame;
                    if (!pressed && !releasedThisFrame) continue;
                    int fid = 1000 + i;
                    UnityEngine.TouchPhase phase;
                    if (releasedThisFrame && !pressed)
                        phase = UnityEngine.TouchPhase.Ended;
                    else if (touch.press.wasPressedThisFrame)
                        phase = UnityEngine.TouchPhase.Began;
                    else
                        phase = UnityEngine.TouchPhase.Moved;

                    s_touches.Add(new TouchInfo
                    {
                        fingerId = fid,
                        position = touch.position.ReadValue(),
                        phase = phase
                    });
                }
                if (s_touches.Count == 0)
                {
                    var pt = ts.primaryTouch;
                    bool pPressed = pt.press.isPressed;
                    bool pReleased = pt.press.wasReleasedThisFrame;
                    if (pPressed || pReleased)
                    {
                        UnityEngine.TouchPhase pPhase;
                        if (pReleased && !pPressed)
                            pPhase = UnityEngine.TouchPhase.Ended;
                        else if (pt.press.wasPressedThisFrame)
                            pPhase = UnityEngine.TouchPhase.Began;
                        else
                            pPhase = UnityEngine.TouchPhase.Moved;
                        s_touches.Add(new TouchInfo
                        {
                            fingerId = 9999,
                            position = pt.position.ReadValue(),
                            phase = pPhase
                        });
                    }
                }
            }

            // --- Editor Force Mobile: mouse acts as one finger ---
            if (ForceTouchSteer && Mouse.current != null)
            {
                Vector2 mp = Mouse.current.position.ReadValue();
                bool pressed = Mouse.current.leftButton.isPressed;
                bool began = Mouse.current.leftButton.wasPressedThisFrame;
                bool released = Mouse.current.leftButton.wasReleasedThisFrame;
                if (pressed || released)
                {
                    UnityEngine.TouchPhase phase;
                    if (released && !pressed)
                        phase = UnityEngine.TouchPhase.Ended;
                    else if (began)
                        phase = UnityEngine.TouchPhase.Began;
                    else
                        phase = UnityEngine.TouchPhase.Moved;
                    s_touches.Add(new TouchInfo
                    {
                        fingerId = 0,
                        position = mp,
                        phase = phase
                    });
                }
            }

            // --- FIRE: dedicated button, plus Editor right-half click for Force Mobile ---
            bool editorRightHalfFire = false;
            if (ForceTouchSteer && Mouse.current != null && Mouse.current.leftButton.isPressed)
            {
                Vector2 mp = Mouse.current.position.ReadValue();
                float edge = Screen.width * leftScreenPortion;
                // Right-half click fires only when it is not on a HUD / cluster button.
                if (mp.x >= edge && !IsPointerOverBlockingUi(mp) && (shootButtonArea == null || !ScreenPointInRect(shootButtonArea, mp)))
                    editorRightHalfFire = true;
            }
            // Backup: a live finger still inside FIRE counts even if the UI relay missed
            // a slide. Relay hold stays true after PointerExit until pointer up.
            bool touchOnFire = false;
            if (shootButtonArea != null)
            {
                for (int i = 0; i < s_touches.Count; i++)
                {
                    var ti = s_touches[i];
                    if (ti.phase == UnityEngine.TouchPhase.Ended || ti.phase == UnityEngine.TouchPhase.Canceled)
                        continue;
                    if (ScreenPointInRect(shootButtonArea, ti.position))
                    {
                        touchOnFire = true;
                        break;
                    }
                }
            }
            shootButtonHeld = relayShootHeld || editorRightHalfFire || touchOnFire;

            // --- Follow the stick owner ---
            float leftEdge = Screen.width * leftScreenPortion;
            bool sawAnchorFinger = false;
            if (anchorFingerId >= 0)
            {
                for (int i = 0; i < s_touches.Count; i++)
                {
                    if (s_touches[i].fingerId != anchorFingerId) continue;
                    var ti = s_touches[i];
                    if (ti.phase == UnityEngine.TouchPhase.Ended || ti.phase == UnityEngine.TouchPhase.Canceled)
                    {
                        ClearLeftAnchor();
                        break;
                    }
                    sawAnchorFinger = true;
                    leftDragDeltaScreen = ti.position - anchorScreen;
                    leftDragDistancePixels = leftDragDeltaScreen.magnitude;
                    UpdateLegacyJoystickVisualFromDelta();
                    break;
                }
                if (anchorFingerId >= 0 && !sawAnchorFinger)
                    ClearLeftAnchor();
            }

            // --- Plant a new stick on a left-half Began that is not on UI ---
            if (anchorFingerId < 0)
            {
                for (int i = 0; i < s_touches.Count; i++)
                {
                    var ti = s_touches[i];
                    if (ti.phase != UnityEngine.TouchPhase.Began)
                        continue;
                    if (ti.position.x >= leftEdge)
                        continue;
                    if (IsInControlExclusion(ti.position))
                        continue;
                    if (IsPointerOverBlockingUi(ti.position))
                        continue;
                    anchorFingerId = ti.fingerId;
                    anchorScreen = ti.position;
                    leftAnchorActive = true;
                    leftDragDeltaScreen = Vector2.zero;
                    leftDragDistancePixels = 0f;
                    break;
                }
            }

            if (!leftAnchorActive)
            {
                leftDragDeltaScreen = Vector2.zero;
                leftDragDistancePixels = 0f;
            }

            // --- Stick vector for aim ---
            if (leftAnchorActive && LeftRotationFromAnchor)
            {
                Vector2 n = leftDragDeltaScreen.normalized;
                joystickInput = new Vector2(
                    Mathf.Clamp(n.x, -1f, 1f),
                    Mathf.Clamp(n.y, -1f, 1f));
            }
            else if (joystickBackground != null)
            {
                ProcessLegacyJoystickFromTouches();
            }
            else
            {
                joystickInput = Vector2.zero;
            }

            if (!leftAnchorActive && s_touches.Count == 0)
            {
                ClearJoystickVisual();
                isJoystickActive = false;
            }
        }

        /// <summary>Alias kept so Update reads as "apply this frame's fingers".</summary>
        private void ApplyPhysicalTouchState()
        {
            GatherActiveTouchesDetailed();
        }

        /// <summary>Drops the stick owner and zeros drag. Facing stays where the hull last aimed.</summary>
        private void ClearLeftAnchor()
        {
            anchorFingerId = -1;
            leftAnchorActive = false;
            leftDragDeltaScreen = Vector2.zero;
            leftDragDistancePixels = 0f;
            if (joystickHandle != null)
                joystickHandle.anchoredPosition = Vector2.zero;
        }

        /// <summary>Moves an optional legacy handle to match stick drag.</summary>
        private void UpdateLegacyJoystickVisualFromDelta()
        {
            if (joystickHandle == null)
                return;
            float r = Mathf.Min(leftDragDistancePixels, joystickRadius);
            Vector2 dir = leftDragDistancePixels > 0.01f ? leftDragDeltaScreen.normalized : Vector2.zero;
            joystickHandle.anchoredPosition = dir * r;
        }

        /// <summary>Legacy on-screen joystick if a background rect is assigned. Live HUD leaves it null.</summary>
        private void ProcessLegacyJoystickFromTouches()
        {
            UnityEngine.Camera uiCam = GetUiCameraForRectTests();
            bool joy = false;
            Vector2 joyNorm = Vector2.zero;
            Vector2 joyAnchored = Vector2.zero;

            for (int i = 0; i < s_touches.Count; i++)
            {
                if (s_touches[i].phase == UnityEngine.TouchPhase.Ended || s_touches[i].phase == UnityEngine.TouchPhase.Canceled)
                    continue;
                Vector2 sp = s_touches[i].position;
                if (shootButtonArea != null && ScreenPointInRect(shootButtonArea, sp))
                    continue;
                if (joystickBackground != null && ScreenPointInRect(joystickBackground, sp))
                {
                    RectTransformUtility.ScreenPointToLocalPointInRectangle(
                        joystickBackground, sp, uiCam, out Vector2 localPoint);
                    Vector2 clamped = Vector2.ClampMagnitude(localPoint, joystickRadius);
                    joyNorm = clamped / joystickRadius;
                    joyAnchored = clamped;
                    joy = true;
                }
            }

            if (joy)
            {
                joystickInput = joyNorm;
                if (joystickHandle != null)
                    joystickHandle.anchoredPosition = joyAnchored;
            }
            else if (!leftAnchorActive)
            {
                joystickInput = Vector2.zero;
                if (joystickHandle != null)
                    joystickHandle.anchoredPosition = Vector2.zero;
            }
        }

        /// <summary>Zeros stick output and recenters an optional legacy handle.</summary>
        private void ClearJoystickVisual()
        {
            joystickInput = Vector2.zero;
            if (joystickHandle != null)
                joystickHandle.anchoredPosition = Vector2.zero;
        }

        /// <summary>Legacy pointer-drag joystick math.</summary>
        private void UpdateJoystick(PointerEventData eventData)
        {
            if (joystickBackground == null || joystickHandle == null) return;

            UnityEngine.Camera uiCam = GetUiEventCamera(eventData);

            RectTransformUtility.ScreenPointToLocalPointInRectangle(
                joystickBackground,
                eventData.position,
                uiCam,
                out Vector2 localPoint);

            Vector2 clamped = Vector2.ClampMagnitude(localPoint, joystickRadius);
            joystickInput = clamped / joystickRadius;

            joystickHandle.anchoredPosition = clamped;
        }

        /// <summary>
        /// World point used to aim the ship from stick drag (camera-relative on XZ).
        /// <paramref name="shipWorldPosition"/> must be the local hull, not NceGameRoot.
        /// </summary>
        public bool TryGetLeftDragAimWorldPoint(UnityEngine.Camera cam, Vector3 shipWorldPosition, out Vector3 worldPoint)
        {
            worldPoint = shipWorldPosition;
            if (!LeftRotationFromAnchor || cam == null)
                return false;

            Vector2 d = leftDragDeltaScreen.normalized;
            if (d.sqrMagnitude < 0.0001f)
                return false;

            // Camera forward/right flattened onto the play plane so "up" on the stick
            // aims toward the top of the screen even if the follow camera is tilted.
            Vector3 f = cam.transform.forward;
            f.y = 0f;
            if (f.sqrMagnitude < 0.0001f) f = Vector3.forward;
            else f.Normalize();
            Vector3 r = cam.transform.right;
            r.y = 0f;
            r.Normalize();
            Vector3 flat = (r * d.x + f * d.y).normalized;
            worldPoint = shipWorldPosition + flat * 10f;
            return true;
        }

        /// <summary>
        /// Unused for the FIRE-button scheme. Kept so older callers compile; always false
        /// because right-half free-aim is gone.
        /// </summary>
        public bool TryGetAimScreenPosition(UnityEngine.Camera gameCamera, out Vector2 screenPosition)
        {
            screenPosition = default;
            return false;
        }

        /// <summary>True when the stick is deflected enough to aim.</summary>
        public bool JoystickDeflectedBeyondDeadZone()
        {
            if (leftAnchorActive && LeftRotationFromAnchor)
                return true;
            float dz = 0.12f;
            return joystickInput.sqrMagnitude >= dz * dz;
        }

        /// <summary>
        /// True when a raycastable HUD graphic sits under this screen point
        /// (upgrade bar, minimap expand, COMMS). Those presses must not plant the stick.
        /// FIRE / cluster buttons are already exclusions; this catches the rest of the cockpit.
        /// </summary>
        bool IsPointerOverBlockingUi(Vector2 screenPoint)
        {
            var eventSystem = EventSystem.current;
            if (eventSystem == null)
                return false;

            if (_uiPointerEventData == null)
                _uiPointerEventData = new PointerEventData(eventSystem);
            else
                _uiPointerEventData.Reset();

            _uiPointerEventData.position = screenPoint;
            _uiRaycastHits.Clear();
            eventSystem.RaycastAll(_uiPointerEventData, _uiRaycastHits);

            // SteerVisual and the full-screen panel disable raycasts. Any remaining hit
            // is a real HUD control or a combat button.
            for (int i = 0; i < _uiRaycastHits.Count; i++)
            {
                var go = _uiRaycastHits[i].gameObject;
                if (go == null)
                    continue;
                // Ignore our own non-blocking chrome if a child still raycasts.
                if (go.GetComponentInParent<MobileInputHandler>() == this &&
                    shootButtonArea != null &&
                    go.transform.IsChildOf(shootButtonArea))
                    return true;
                if (IsInControlExclusion(screenPoint))
                    return true;
                // Any other raycastable graphic (upgrade strip, map, comms) blocks plant.
                return true;
            }
            return false;
        }
    }
}

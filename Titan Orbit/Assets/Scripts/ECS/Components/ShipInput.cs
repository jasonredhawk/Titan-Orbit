using Unity.Collections;
using Unity.Mathematics;
using Unity.NetCode;

namespace TitanOrbit.ECS
{
    /// <summary>
    /// Owner client input for predicted ship movement and combat. Implements
    /// <see cref="IInputComponentData"/> — NetCode serializes this from client to server each tick
    /// and applies it to predicted ghosts on the client during <see cref="GhostInputSystemGroup"/>.
    /// Filled by <see cref="Game.ShipInputBridge"/> on the client. Paired with
    /// <see cref="ShipInputApplySystem"/> which copies pending input onto the local ghost.
    /// </summary>
    public struct ShipInput : IInputComponentData
    {
        // --- Type members ---
        /// <summary>Normalized aim direction on the XZ plane (mouse relative to ship).</summary>
        [GhostField(Quantization = 1000)]
        public float2 AimPlanarDir;

        /// <summary>
        /// Flight heading for an AI hull whose guns are aimed separately.
        /// Humans leave this at zero, so a MEGA Shift still locks the hull and a
        /// regular ship still yaws toward the cursor. A titan brain writes the
        /// direction the hull should yaw while the turrets keep
        /// <see cref="AimPlanarDir"/>. A regular AI fight does the same in Point
        /// mode: the nose flies the circle, and the guns stay on the lead.
        /// Thrust is still along the nose.
        /// </summary>
        [GhostField(Quantization = 1000)]
        public float2 MovePlanarDir;

        /// <summary>True while forward thrust is held (right-click hold).</summary>
        [GhostField]
        public bool Thrust;

        /// <summary>
        /// [TITAN-ORBIT] Shift held (does <b>not</b> require thrust).
        /// Regular ships: OVERDRIVE intent only. The hull still yaws toward the
        /// cursor. Burst speed/drain still require Thrust and energy. Weapon
        /// aim is Game Manager Forward (nose) or Point (this mouse point while
        /// it is in front of the hull, including while thrusting and while
        /// gliding). This bit does not change that.
        /// MEGA hulls: no overdrive. This bit locks heading and puts every gun, lasers
        /// included, on the mouse point (<see cref="AimPlanarDir"/> ×
        /// <see cref="AimDistance"/>), including behind the nose. With the GameManager
        /// checkbox on, every gun picks its own target instead, even before Fire.
        /// An AI titan sets it while an enemy is in range, with a flight heading in
        /// <see cref="MovePlanarDir"/>. That heading keeps the hull yawing and the guns
        /// on the brain's aim point whatever the checkbox says.
        /// With this bit up (Shift released), projectile guns use the regular-ship
        /// rule: the mouse point while it is in front of the hull, thrusting or
        /// gliding. Lasers auto-aim. Fire is always required to shoot.
        /// </summary>
        [GhostField]
        public bool Overdrive;

        /// <summary>
        /// [NETCODE] InputEvent — tracks "pressed this tick" for one-shot actions like firing.
        /// Not set on a tick without its own command, so a held trigger blinks when the
        /// client draws fewer frames than there are ticks. Weapons read
        /// <see cref="IsFireDown"/> instead.
        /// </summary>
        [GhostField]
        public InputEvent Fire;

        /// <summary>
        /// [NETCODE] InputEvent — B key / CycleBullet action. Server increments
        /// <see cref="ShipLoadoutState.RuntimeBulletIndex"/> when set (same pattern as <see cref="Fire"/>).
        /// </summary>
        [GhostField]
        public InputEvent CycleBullet;

        /// <summary>
        /// [NETCODE] InputEvent — Q / FireRocket when the loadout caret is on a rocket.
        /// Server <c>ShipRocketFireSystem</c> consumes
        /// one store rocket charge (unless infinite-rocket debug) and spawns a homing shot.
        /// </summary>
        [GhostField]
        public InputEvent FireRocket;

        /// <summary>
        /// When true, skip space-brake deceleration (frictionless coast). Default
        /// <c>false</c> so <c>default(ShipInput)</c> / baked ghosts still brake.
        /// Left Ctrl toggles this via <c>PlayerInputHandler</c>.
        /// </summary>
        [GhostField]
        public bool DisableSpaceBrakes;

        /// <summary>When true at a landed moon, gems transfer to the planet (manual or auto-deposit toggle).</summary>
        [GhostField]
        public bool WantDepositGems;

        /// <summary>
        /// Which rocket HUD row to fire (0 = first pack). Client <c>RocketSlotSelection</c>
        /// updates this every tick; the server maps it onto the equipment buffer.
        /// Kept last so older command layouts still line up on <see cref="DisableSpaceBrakes"/>.
        /// </summary>
        [GhostField]
        public int SelectedRocketSlot;

        /// <summary>
        /// [NETCODE] InputEvent — Q while the loadout caret is on a mine pack.
        /// Server <c>ShipMineDeploySystem</c> consumes one store mine charge (unless
        /// infinite-mine debug) and appends a deployed mine.
        /// Appended after <see cref="SelectedRocketSlot"/> so older command layouts still line up.
        /// </summary>
        [GhostField]
        public InputEvent PlaceMine;

        /// <summary>
        /// Which mine HUD row to place (0 = first pack). Client <c>MineSlotSelection</c>
        /// updates this every tick; the server maps it onto the equipment buffer.
        /// </summary>
        [GhostField]
        public int SelectedMineSlot;

        /// <summary>
        /// Planar distance from the local hull (or turret pad) to the mouse world
        /// point, in world units. <see cref="AimPlanarDir"/> stays a unit vector so
        /// existing yaw / turret code does not change.
        /// <para>
        /// [TITAN-ORBIT] MEGA guns and regular weapon components need this so each
        /// muzzle aims at the same world point (streams converge) instead of sharing
        /// one direction (parallel volleys that miss the cursor on wide hulls).
        /// </para>
        /// Appended after <see cref="SelectedMineSlot"/> so older command layouts
        /// still line up on the fields above.
        /// </summary>
        [GhostField(Quantization = 10)]
        public float AimDistance;

        /// <summary>
        /// [NETCODE] InputEvent — bullet-type HUD tile click. Server
        /// <c>ShipCycleBulletSystem</c> writes <see cref="ShipLoadoutState.RuntimeBulletIndex"/>
        /// to <see cref="SelectedBulletBank"/> when the index is legal (owned loadout, or
        /// every catalog bank when GameManager cycle-all is on).
        /// Appended after <see cref="AimDistance"/> so older command layouts still line up.
        /// </summary>
        [GhostField]
        public InputEvent SetBulletBank;

        /// <summary>
        /// <c>BulletVfxBank</c> category index requested by a HUD click. Only applied on
        /// the tick <see cref="SetBulletBank"/> is set — sticky every-tick writes would
        /// fight B-key increment.
        /// </summary>
        [GhostField]
        public int SelectedBulletBank;

        /// <summary>
        /// True while V is held to dump cargo as world gems. Server
        /// <c>ShipVoluntaryGemExpelSystem</c> pulses while this is set.
        /// Appended after <see cref="SelectedBulletBank"/> so older command layouts
        /// still line up on the fields above.
        /// </summary>
        [GhostField]
        public bool WantExpelGems;

        /// <summary>
        /// [NETCODE] InputEvent — arsenal HUD click. Server
        /// <c>ShipWeaponArmSystem</c> writes <see cref="ShipWeaponArmState"/> from
        /// <see cref="WeaponArmMode"/> / <see cref="WeaponArmIndex"/> /
        /// <see cref="WeaponArmEnabled"/> on that tick only.
        /// Appended after <see cref="WantExpelGems"/> so older command layouts still line up.
        /// </summary>
        [GhostField]
        public InputEvent SetWeaponArm;

        /// <summary>
        /// <see cref="ShipWeaponArmState.ModeMount"/> or <see cref="ShipWeaponArmState.ModeKind"/>.
        /// Only applied on the tick <see cref="SetWeaponArm"/> is set.
        /// </summary>
        [GhostField]
        public byte WeaponArmMode;

        /// <summary>
        /// Mount buffer index, or a <see cref="ShipWeaponKind"/> byte when
        /// <see cref="WeaponArmMode"/> is kind. Same one-shot rule as
        /// <see cref="SelectedBulletBank"/>.
        /// </summary>
        [GhostField]
        public int WeaponArmIndex;

        /// <summary>1 = arm / fire, 0 = mute. Explicit set so prediction does not toggle twice.</summary>
        [GhostField]
        public byte WeaponArmEnabled;

        /// <summary>
        /// Idle theatrical orbit, living hull, thrust up. The owner is not flying.
        /// Server <c>TheatricalAutopilotServerSystem</c> attaches the bot brain until
        /// this bit clears. Appended after <see cref="WeaponArmEnabled"/> so older
        /// command layouts still line up. The thrust-down frame sends this false so
        /// the motor sees the player's stick on that same tick. Death theatrical
        /// leaves it clear — a wreck is not flown.
        /// </summary>
        [GhostField]
        public bool TheatricalAutopilot;

        /// <summary>
        /// True while X is held to drop troop spheres astern. Server
        /// <c>ShipVoluntaryTroopDropSystem</c> pulses while this is set.
        /// The people leave the hold immediately (the hull gets lighter) and sit in
        /// space until a friendly ship scoops them or someone shoots the pod.
        /// Appended after <see cref="TheatricalAutopilot"/> so older command layouts
        /// still line up on the fields above.
        /// </summary>
        [GhostField]
        public bool WantDropTroops;

        /// <summary>
        /// Idle theatrical jobs for this hull only. Bits of
        /// <see cref="TheatricalAiFocus"/>. The brain picks among the bits that are
        /// on. 0 means idle: the hull stops. The client sends <see cref="TheatricalAiFocus.All"/>
        /// until the player turns jobs off. The server reads it while
        /// <see cref="TheatricalAutopilot"/> is set, before the brain replaces this
        /// command with its own stick. Spawned bots ignore it.
        /// Appended after <see cref="WantDropTroops"/> so older command layouts
        /// still line up on the fields above.
        /// </summary>
        [GhostField]
        public byte TheatricalFocus;

        /// <summary>
        /// True while the fire button is held, written together with <see cref="Fire"/>.
        /// <para>
        /// [NETCODE] The client sends one command per drawn frame. At 30 FPS every other
        /// 60 Hz tick has none, and the server repeats the last command there. A repeated
        /// <see cref="Fire"/> reads as not pressed, which cut cannon-laser damage to a third on
        /// phones. A repeated bool stays true, the same as <see cref="Thrust"/>.
        /// </para>
        /// Bots leave this false and write <see cref="Fire"/> every tick.
        /// Appended after <see cref="TheatricalFocus"/> so older command layouts
        /// still line up on the fields above.
        /// </summary>
        [GhostField]
        public bool FireHeld;

        /// <summary>
        /// The trigger is down on this tick, including ticks that repeat an earlier
        /// command. A method, not a property, so it is never taken for a command field.
        /// </summary>
        public bool IsFireDown() => FireHeld || Fire.IsSet;

        public FixedString512Bytes ToFixedString() =>
            $"ShipInput[t={Thrust},o={Overdrive},f={Fire.Count},c={CycleBullet.Count},r={FireRocket.Count},m={PlaceMine.Count},b={!DisableSpaceBrakes},d={WantDepositGems},s={SelectedRocketSlot},n={SelectedMineSlot},ad={AimDistance},sb={SetBulletBank.Count},bb={SelectedBulletBank},e={WantExpelGems},wa={SetWeaponArm.Count},wm={WeaponArmMode},wi={WeaponArmIndex},we={WeaponArmEnabled},ta={TheatricalAutopilot},td={WantDropTroops},tf={TheatricalFocus}]";
    }
}

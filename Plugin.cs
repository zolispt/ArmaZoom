using System;
using System.Reflection;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using KeyboardShortcut = BepInEx.Unity.IL2CPP.Configuration.KeyboardShortcut;
using Comfort.Common;
using EFT;
using EFT.CameraControl;
using HarmonyLib;
using SPTushonka.Reflection.Il2Cpp;
using SPTushonka.Reflection.Patching;
using UnityEngine;

namespace ArmaZoom;

// arma has this thing where right click aims, but if you just hold it you zoom in
// without raising the gun. this does the same here. click = aim, hold = zoom.
// they dont stack, holding never aims.
//
// two things that cost me a rewrite each, in case someone forks this:
//
//   GamePlayerOwner.AddIgnoreInputCommands does nothing. it doesnt throw, it just
//   doesnt block anything. so aiming has to be blocked at the actual aim methods,
//   thats why the patches at the bottom go for ToggleAim and SetAim instead of
//   the input.
//
//   CameraManager.Fov is just a stored setting, its not what renders. the one that
//   actually reaches your screen is CameraManager.Camera.fieldOfView.
//
// theres a diagnostics toggle that logs what every press did. turn it on if
// something is weird, it tells you which half is broken.
[BepInPlugin(Guid, "Arma Zoom", "2.0.0")]
[BepInDependency("com.sptushonka.core")]
public class Plugin : BasePlugin
{
    public const string Guid = "com.zolispt.armazoom";

    internal static Plugin Instance;
    internal new static ManualLogSource Log;

    /// true while a press counts as a zoom hold. the aim patches read this.
    internal static bool OwnsAim;

    /// set while we replay an aim toggle on purpose, so the patch lets that one through.
    internal static bool Replaying;

    internal static ConfigEntry<bool> Enabled;
    internal static ConfigEntry<bool> Diagnostics;

    private ConfigEntry<float> _holdThreshold;
    private ConfigEntry<float> _zoomFactor;
    private ConfigEntry<float> _transition;
    private ConfigEntry<bool> _clickAims;
    private ConfigEntry<KeyboardShortcut> _key;

    private float _baseFov;
    private float _currentFov;
    private bool _holding;
    private bool _applying;
    private float _pressedAt;
    private bool _wasDown;
    private ConfigEntry<bool> _ignoreModifiers;

    /// the aim state. we own it instead of reading the games one, and reading it was
    /// actually the bug: the game handles the button before this Update runs, so asking
    /// "was i aiming before the press" gives you the state from AFTER the game already
    /// reacted. so a click from the hip looked like a click while aiming and flipped
    /// the wrong way.
    private bool _wantAim;
    private float _nextNudge;

    public override void Load()
    {
        Instance = this;
        Log = base.Log;
        Il2CppInjection.RegisterAll(typeof(Plugin).Assembly, Log);

        Enabled = Config.Bind("1. General", "Enabled", true,
            "Hold the right mouse button to zoom. Click it to aim.");

        _key = Config.Bind("1. General", "Zoom button", new KeyboardShortcut(KeyCode.Mouse1),
            "Which button to hold. Whatever this is, holding it zooms and does not aim.");

        _holdThreshold = Config.Bind("1. General", "Hold before zooming", 0.18f,
            new ConfigDescription("Seconds. Under this the press counts as a click and aims; over it, " +
                "it zooms and does not aim.",
                new AcceptableValueRange<float>(0.05f, 1f)));

        _clickAims = Config.Bind("1. General", "Click still aims", true,
            "On, a quick click toggles aim the way it always did. Off, the button only ever zooms.");

        _ignoreModifiers = Config.Bind("1. General", "Leave the button alone with Alt or Ctrl held", true,
            "Left Alt and Left Control change the zoom level on a variable optic and cycle sights, "
            + "both alongside the right mouse button. With this on the button is the game's while "
            + "either is held, so those bindings no longer drop you out of your sights.");

        _zoomFactor = Config.Bind("2. Zoom", "Field of view multiplier", 0.6f,
            new ConfigDescription("Applied to whatever field of view the game is currently using, so it " +
                "respects your FOV setting rather than fighting it. 0.6 is a little under two times " +
                "magnification. Lower zooms further.",
                new AcceptableValueRange<float>(0.2f, 1f)));

        _transition = Config.Bind("2. Zoom", "Transition time", 0.12f,
            new ConfigDescription("Seconds to ease in and out. Zero snaps.",
                new AcceptableValueRange<float>(0f, 1f)));

        Diagnostics = Config.Bind("3. Diagnostics", "Log what each press did", false,
            "Writes one line per press to the BepInEx log: how long it was held, whether aiming was " +
            "blocked, and the field of view before and after. Turn this on if the zoom is not " +
            "behaving, the line tells you which half is at fault instead of guessing.");

        // every patch gets enabled on its own. if one cant bind it shouldnt kill the
        // plugin, because an exception out of Awake makes unity stop calling Update
        // completely, so one bad patch quietly turns the whole mod into nothing.
        // thats exactly what happened with SetAim.
        Enable(new ToggleAimPatch(), "ToggleAim");
        Enable(new SetAimIndexPatch(), "SetAim(int)");
        Enable(new SetAimBoolPatch(), "SetAim(bool)");

        AddComponent<ArmaZoomBehaviour>();
        ModulePatch.Summarise("Arma Zoom");
        Log.LogInfo($"Arma Zoom 2.0.0 ready on {_key.Value}: click aims, hold zooms.");
    }

    private void Enable(ModulePatch patch, string name)
    {
        try
        {
            patch.Enable();
        }
        catch (System.Exception ex)
        {
            Log.LogError($"Could not hook {name}, carrying on without it: {ex.Message}");
        }
    }

    internal void TickUpdate()
    {
        var player = LocalPlayer();

        // not while youre in the btr. your gun is pointed at a wall in there so theres
        // nothing to zoom at anyway, and the vehicle does its own camera stuff which
        // this would just fight with. falling into the not usable branch below also
        // clears OwnsAim so the aim button goes back to the game.
        bool usable = Enabled.Value && player != null && !UiIsOpen() && !InBtr(player);

        if (!usable)
        {
            _holding = false;
            _wasDown = false;
            OwnsAim = false;
            // out of a raid the latch means nothing, and dragging it into the next one
            // would start you aiming for no reason
            if (player == null) _wantAim = false;
            return;
        }

        // left alt and left ctrl belong to the game, they change magnification on
        // variable optics and cycle sights, and both of them are used together with
        // right mouse. taking the button while one of those is held just dropped you
        // out of your sights.
        if (_ignoreModifiers.Value && (Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.LeftControl)))
        {
            _holding = false;
            OwnsAim = false;
            // this press is the games, so it shouldnt count as our click when its let go
            _wasDown = false;
            return;
        }

        bool down = Held(_key.Value);

        if (down && !_wasDown) _pressedAt = Time.unscaledTime;

        float heldFor = Time.unscaledTime - _pressedAt;

        // the button is ours for the whole press, doesnt matter what the sights were
        // doing when it went down. checking "was not already aiming" here is what let
        // a press while aimed slip through to the game.
        OwnsAim = down;

        if (!down && _wasDown)
        {
            bool wasClick = heldFor < _holdThreshold.Value;

            // a click flips our own latch. a hold was only ever a zoom so it leaves it
            // alone, the sights come back how you left them.
            if (wasClick && _clickAims.Value) _wantAim = !_wantAim;

            if (Diagnostics.Value)
            {
                Log.LogInfo($"press {heldFor:0.000}s -> {(wasClick ? "click" : "hold")}; " +
                               $"want={_wantAim} actual={IsAiming(player)}; " +
                               $"fov base={_baseFov:0.0} applied={_currentFov:0.0} " +
                               $"camera={(CameraOf()?.fieldOfView ?? -1f):0.0}");
            }
        }

        _wasDown = down;
        _holding = down && heldFor >= _holdThreshold.Value;
    }

    /// runs after everything else that touches the camera or the sights this frame,
    /// so whatever we write here is what you actually see.
    internal void TickLateUpdate()
    {
        var player = LocalPlayer();

        // same reason as up in Update. has to be here too because this is the method
        // that actually writes the fov and holds the sights.
        if (InBtr(player))
        {
            _holding = false;
            _applying = false;
            return;
        }

        Sights(player);

        var camera = CameraOf();
        if (camera == null) { _applying = false; return; }

        if (!_holding && !_applying)
        {
            // doing nothing, so just follow whatever the game is doing, that way we
            // always ease out of the real value
            _baseFov = camera.fieldOfView;
            return;
        }

        float target = _holding ? _baseFov * _zoomFactor.Value : _baseFov;

        if (!_applying)
        {
            _currentFov = camera.fieldOfView;
            _applying = true;
        }

        _currentFov = _transition.Value <= 0f
            ? target
            : Mathf.Lerp(_currentFov, target, Mathf.Clamp01(Time.unscaledDeltaTime / _transition.Value));

        // the cameras own fieldOfView, NOT CameraManager.Fov. that one is just the
        // stored setting and doesnt always reach the render.
        camera.fieldOfView = _currentFov;

        if (!_holding && Mathf.Abs(_currentFov - _baseFov) < 0.05f)
        {
            camera.fieldOfView = _baseFov;
            _applying = false;
        }
    }

    /// keeps the sights at whatever this mod says, every frame.
    ///
    /// waiting a bit and then setting it wasnt enough. the button is the games own
    /// aim binding so the game keeps its own opinion and puts it back the second we
    /// stop looking, thats why a click looked like it aimed and then just gave up.
    /// owning the state all the time is the only version that actually works, and it
    /// costs nothing because in this game the button is the only thing that aims anyway.
    ///
    /// turning aim ON goes through ToggleAim so you get the proper raise animation.
    /// turning it OFF is just setting it directly, that one worked since the first
    /// version. the nudge is rate limited so a state that refuses to change cant turn
    /// into a toggle loop.
    private void Sights(Player player)
    {
        if (player == null) return;

        // the latch decides the sights, a hold never argues with it.
        //
        // this used to be !_wasDown && _wantAim, so a press forced the sights down no
        // matter what. thats correct when you hip fire, hold to zoom without raising
        // the gun. but its wrong the rest of the time, if you were already aiming then
        // holding to look closer kicked you out of the sights, which is the opposite
        // of what you want.
        //
        // now a hold only adds zoom. aiming stays aiming and zooms the same amount hip
        // fire does, hip fire stays hip fire.
        bool want = _wantAim;
        bool actual = IsAiming(player);
        if (want == actual) return;

        if (!want)
        {
            SetAiming(player, false);
            return;
        }

        if (Time.unscaledTime < _nextNudge) return;
        _nextNudge = Time.unscaledTime + 0.05f;
        ReplayAim(player);
    }

    // ---------------------------------------------------------------- helpers

    private static Camera CameraOf()
    {
        try
        {
            var manager = CameraManager.Instance;
            if (manager?.Camera != null) return manager.Camera;
        }
        catch { }
        return Camera.main;
    }

    private static Player.FirearmController Firearm(Player player) =>
        player?.HandsController as Player.FirearmController;

    private static bool IsAiming(Player player) => Firearm(player)?.IsAiming ?? false;

    private static void ReplayAim(Player player)
    {
        var firearm = Firearm(player);
        if (firearm == null) return;

        Replaying = true;
        try { firearm.ToggleAim(); }
        catch { /* empty hands, knife, grenade, nothing to aim with */ }
        finally { Replaying = false; }
    }

    private static void SetAiming(Player player, bool value)
    {
        try
        {
            var firearm = Firearm(player);
            if (firearm != null) firearm.IsAiming = value;
        }
        catch { }
    }

    /// not KeyboardShortcut.IsPressed(). that one is made for config menus, bepinex
    /// builds a block list out of every key code it knows and then refuses the
    /// shortcut if any key outside of it is held. so it only worked while standing
    /// perfectly still, because walking holds W.
    private static bool Held(KeyboardShortcut shortcut)
    {
        if (shortcut.MainKey == KeyCode.None) return false;
        foreach (var modifier in shortcut.Modifiers)
        {
            if (!Input.GetKey(modifier)) return false;
        }
        return Input.GetKey(shortcut.MainKey);
    }

    private static bool UiIsOpen() => Cursor.visible || Cursor.lockState == CursorLockMode.None;

    /// any btr state thats not Outside, so walking up to it, getting in, riding,
    /// getting out.
    private static bool InBtr(Player player)
    {
        try { return player != null && player.BtrState != EPlayerBtrState.Outside; }
        catch { return false; }
    }

    private static Player LocalPlayer()
    {
        var players = Singleton<GameWorld>.Instance?.RegisteredPlayers;
        if (players == null) return null;

        foreach (var obj in players)
        {
            if (obj is not Player player || !player.IsYourPlayer) continue;
            return player.HealthController != null && player.HealthController.IsAlive ? player : null;
        }
        return null;
    }
}

public class ArmaZoomBehaviour : MonoBehaviour
{
    public ArmaZoomBehaviour(IntPtr ptr) : base(ptr)
    {
    }

    private void Update() => Plugin.Instance?.TickUpdate();

    private void LateUpdate() => Plugin.Instance?.TickLateUpdate();
}

/// aiming gets blocked where it actually happens, not where its asked for.
/// blocking the input command needed the game to cooperate, this doesnt.
public class ToggleAimPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod() =>
        AccessTools.Method(typeof(Player.FirearmController), nameof(Player.FirearmController.ToggleAim));

    [PatchPrefix]
    public static bool PatchPrefix()
    {
        if (!Plugin.Enabled.Value || Plugin.Replaying || !Plugin.OwnsAim) return true;
        if (Plugin.Diagnostics.Value) Plugin.Log.LogInfo("blocked ToggleAim (button is ours this press)");
        return false;
    }
}

/// SetAim is overloaded, theres a SetAim(int) and a SetAim(bool), so you have to
/// give the argument types. without them AccessTools throws AmbiguousMatchException
/// and that exception is what silently killed this whole plugin once.
public class SetAimIndexPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod() =>
        AccessTools.Method(typeof(Player.FirearmController), nameof(Player.FirearmController.SetAim),
            [typeof(int)]);

    [PatchPrefix]
    public static bool PatchPrefix()
    {
        if (!Plugin.Enabled.Value || Plugin.Replaying || !Plugin.OwnsAim) return true;
        if (Plugin.Diagnostics.Value) Plugin.Log.LogInfo("blocked SetAim(int)");
        return false;
    }
}

public class SetAimBoolPatch : ModulePatch
{
    protected override MethodBase GetTargetMethod() =>
        AccessTools.Method(typeof(Player.FirearmController), nameof(Player.FirearmController.SetAim),
            [typeof(bool)]);

    [PatchPrefix]
    public static bool PatchPrefix(bool value)
    {
        // only block it turning aim ON, letting it turn aim off is fine
        if (!Plugin.Enabled.Value || Plugin.Replaying || !Plugin.OwnsAim || !value) return true;
        if (Plugin.Diagnostics.Value) Plugin.Log.LogInfo("blocked SetAim(true)");
        return false;
    }
}

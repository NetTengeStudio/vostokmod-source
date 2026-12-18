using System;
using System.Xml.Linq;
using Barotrauma;
using Barotrauma.Plugins;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using Vostok.Core;

namespace Vostok.Vehicles;

internal sealed class VehicleControlSetting : BaseSetting<string>
{
    private static readonly Keys[] CaptureKeys = (Keys[])Enum.GetValues(typeof(Keys));
    internal readonly KeyOrMouse DefaultBinding;
    private readonly LocalizedString label;
    private readonly Action onChanged;
    private KeyOrMouse parsed;
    private bool capturing;
    private GUIButton button;

    internal KeyOrMouse Binding => parsed;

    internal VehicleControlSetting(Identifier identifier, KeyOrMouse defaultBinding, LocalizedString label, Action onChanged)
        : base(identifier, Format(defaultBinding))
    {
        DefaultBinding = defaultBinding;
        this.label = label;
        this.onChanged = onChanged;
        parsed = defaultBinding;
        ShowInUI = true;
        SyncMode = SettingSyncMode.NoSync;
    }

    internal static string Format(KeyOrMouse km)
    {
        if (km == null) return "None";
        if (km.MouseButton != MouseButton.None) return km.MouseButton.ToString();
        return km.Key.ToString();
    }

    internal static KeyOrMouse Parse(string raw, KeyOrMouse fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        if (Enum.TryParse(raw.Trim(), true, out MouseButton mb) && mb != MouseButton.None) return new KeyOrMouse(mb);
        if (Enum.TryParse(raw.Trim(), true, out Keys key)) return new KeyOrMouse(key);
        return fallback;
    }

    private void SyncParsed(bool interactive)
    {
        KeyOrMouse next = Parse(Value, DefaultBinding);
        bool changed = parsed == null || parsed.Key != next.Key || parsed.MouseButton != next.MouseButton;
        parsed = next;
        if (interactive && changed) onChanged?.Invoke();
    }

    public override void Set(string newValue) { base.Set(newValue); SyncParsed(interactive: true); }
    public override void Load(XElement element) { Value = element.GetAttributeString("value", DefaultValue); SyncParsed(interactive: false); }
    public override void Save(XElement element) => element.SetAttributeValue("value", Value);
    public override void ResetToDefault() { base.ResetToDefault(); capturing = false; SyncParsed(interactive: false); }
    public override void Apply() { base.Apply(); capturing = false; SyncParsed(interactive: true); }
    public override void Revert() { base.Revert(); capturing = false; }

    public override void CreateUI()
    {
        MainUI = new GUIFrame(new RectTransform((1.0f, 0.08f), null), style: null);
        var row = new GUILayoutGroup(new RectTransform(Vector2.One, MainUI.RectTransform), isHorizontal: true);
        new GUITextBlock(new RectTransform((0.58f, 1.0f), row.RectTransform), label);
        button = new GUIButton(new RectTransform((0.42f, 1.0f), row.RectTransform), PendingValue)
        {
            OnClicked = (_, _) => { capturing = !capturing; return true; },
            OnAddedToGUIUpdateList = _ =>
            {
                button.Enabled = CanClientEdit;
                if (capturing)
                {
                    if (PlayerInput.KeyHit(Keys.Escape)) { capturing = false; }
                    else if (PlayerInput.SecondaryMouseButtonClicked()) { PendingValue = nameof(MouseButton.SecondaryMouse); capturing = false; }
                    else if (PlayerInput.MidButtonClicked()) { PendingValue = nameof(MouseButton.MiddleMouse); capturing = false; }
                    else if (PlayerInput.Mouse4ButtonClicked()) { PendingValue = nameof(MouseButton.MouseButton4); capturing = false; }
                    else if (PlayerInput.Mouse5ButtonClicked()) { PendingValue = nameof(MouseButton.MouseButton5); capturing = false; }
                    else
                    {
                        for (int i = 0; i < CaptureKeys.Length; i++)
                        {
                            Keys k = CaptureKeys[i];
                            if (k == Keys.None || k == Keys.Escape || !PlayerInput.KeyHit(k)) continue;
                            PendingValue = k.ToString();
                            capturing = false;
                            break;
                        }
                    }
                }
                button.Text = capturing ? "..." : PendingValue;
            }
        };
    }
}

internal sealed class VehicleControl
{
    private readonly KeyOrMouse fallback;
    internal readonly string Name;
    internal readonly int Role;
    internal VehicleControlSetting Setting;

    internal VehicleControl(string name, Keys key, int role = -1)
    { Name = name; Role = role; fallback = new KeyOrMouse(key); }

    internal VehicleControl(string name, MouseButton mouse, int role = -1)
    { Name = name; Role = role; fallback = new KeyOrMouse(mouse); }

    internal KeyOrMouse DefaultBinding => fallback;
    internal KeyOrMouse Value => Setting?.Binding ?? fallback;

    internal bool IsHit()
    {
        KeyOrMouse km = Value;
        if (km.MouseButton != MouseButton.None) return IsMouseHit(km.MouseButton);
        return km.Key != Keys.None && PlayerInput.KeyHit(km.Key);
    }

    internal bool IsDown()
    {
        KeyOrMouse km = Value;
        if (km.MouseButton != MouseButton.None) return IsMouseDown(km.MouseButton);
        return km.Key != Keys.None && PlayerInput.KeyDown(km.Key);
    }

    private static bool IsMouseHit(MouseButton button) => button switch
    {
        MouseButton.PrimaryMouse => PlayerInput.PrimaryMouseButtonClicked(),
        MouseButton.SecondaryMouse => PlayerInput.SecondaryMouseButtonClicked(),
        MouseButton.MiddleMouse => PlayerInput.MidButtonClicked(),
        MouseButton.MouseButton4 => PlayerInput.Mouse4ButtonClicked(),
        MouseButton.MouseButton5 => PlayerInput.Mouse5ButtonClicked(),
        MouseButton.MouseWheelUp => PlayerInput.ScrollWheelSpeed > 0,
        MouseButton.MouseWheelDown => PlayerInput.ScrollWheelSpeed < 0,
        _ => false
    };

    private static bool IsMouseDown(MouseButton button) => button switch
    {
        MouseButton.PrimaryMouse => PlayerInput.PrimaryMouseButtonHeld(),
        MouseButton.SecondaryMouse => PlayerInput.SecondaryMouseButtonHeld(),
        MouseButton.MiddleMouse => PlayerInput.MidButtonHeld(),
        MouseButton.MouseButton4 => PlayerInput.Mouse4ButtonHeld(),
        MouseButton.MouseButton5 => PlayerInput.Mouse5ButtonHeld(),
        MouseButton.MouseWheelUp => PlayerInput.ScrollWheelSpeed > 0,
        MouseButton.MouseWheelDown => PlayerInput.ScrollWheelSpeed < 0,
        _ => false
    };

    internal bool Matches(KeyOrMouse native) => native != null && Value.Key == native.Key && Value.MouseButton == native.MouseButton;
    public override string ToString() => Value.ToString();
}

internal static class VehicleClientSettings
{
    internal static readonly VehicleControl Driver = new("driver", Keys.D1);
    internal static readonly VehicleControl Gunner = new("gunner", Keys.D2);
    internal static readonly VehicleControl Commander = new("commander", Keys.D3);
    internal static readonly VehicleControl CrewSeat = new("crewSeat", Keys.D4);
    internal static readonly VehicleControl Exit = new("exit", Keys.X);
    internal static readonly VehicleControl Heater = new("cabHeater", Keys.F);
    internal static readonly VehicleControl Parking = new("parkingBrake", Keys.P, 0);
    internal static readonly VehicleControl Lamps = new("truckLights", Keys.L, 0);
    internal static readonly VehicleControl Horn = new("truckHorn", Keys.B, 0);
    internal static readonly VehicleControl Ignition = new("ignition", Keys.J, 0);
    internal static readonly VehicleControl Forward = new("forward", Keys.I, 0);
    internal static readonly VehicleControl Reverse = new("reverse", Keys.K, 0);
    internal static readonly VehicleControl Brake = new("brake", Keys.Space, 0);
    internal static readonly VehicleControl TurnAround = new("turnAround", Keys.T, 0);
    internal static readonly VehicleControl Ammunition = new("ammunition", Keys.B, 1);
    internal static readonly VehicleControl OpticMode = new("opticMode", Keys.N, 1);
    internal static readonly VehicleControl TargetLock = new("targetLock", Keys.P, 1);
    internal static readonly VehicleControl Rangefinder = new("rangefinder", Keys.R, 1);
    internal static readonly VehicleControl RangeIncrease = new("rangeIncrease", Keys.PageUp, 1);
    internal static readonly VehicleControl RangeDecrease = new("rangeDecrease", Keys.PageDown, 1);
    internal static readonly VehicleControl RangeClear = new("rangeClear", Keys.Delete, 1);
    internal static readonly VehicleControl Hatch = new("hatch", Keys.H, 2);
    internal static readonly VehicleControl MachineGunReload = new("machineGunReload", Keys.Y, 2);
    internal static readonly VehicleControl Smoke = new("smoke", Keys.G);
    internal static readonly VehicleControl Launcher = new("launcher", Keys.F, 1);
    internal static readonly VehicleControl RadioMode = new("radioMode", Keys.F6);
    internal static readonly VehicleControl RadioChannel = new("radioChannel", Keys.F7);
    internal static readonly VehicleControl TurretLeft = new("turretLeft", Keys.U, 1);
    internal static readonly VehicleControl TurretRight = new("turretRight", Keys.O, 1);
    internal static readonly VehicleControl MachineGunFire = new("machineGunFire", MouseButton.PrimaryMouse, 2);
    internal static readonly VehicleControl CoaxialFire = new("coaxialFire", MouseButton.SecondaryMouse, 1);
    internal static readonly VehicleControl Charge = new("charge", Keys.C, 1);
    internal static readonly VehicleControl Trajectory = new("trajectory", Keys.V, 1);
    internal static readonly VehicleControl FireComputer = new("fireComputer", Keys.M, 1);
    internal static readonly VehicleControl CorrectLeft = new("correctLeft", Keys.OemOpenBrackets);
    internal static readonly VehicleControl CorrectRight = new("correctRight", Keys.OemCloseBrackets);
    internal static readonly VehicleControl PedalLeft = new("pedalLeft", Keys.Q, 0);
    internal static readonly VehicleControl PedalRight = new("pedalRight", Keys.E, 0);
    internal static readonly VehicleControl LandingGear = new("landingGear", Keys.L, 0);
    internal static readonly VehicleControl Stabilization = new("stabilization", Keys.Z, 0);
    internal static readonly VehicleControl MfdPage = new("mfdPage", Keys.F8);
    internal static readonly VehicleControl CockpitCursor = new("cockpitCursor", Keys.F9);
    internal static readonly VehicleControl MasterCaution = new("masterCaution", Keys.Back);
    internal static readonly VehicleControl WeaponSelect = new("weaponSelect", Keys.F5, 1);
    internal static readonly VehicleControl Flares = new("flares", Keys.OemComma);
    internal static readonly VehicleControl Chaff = new("chaff", Keys.OemPeriod);
    internal static readonly VehicleControl RadarPower = new("radarPower", Keys.F10, 1);
    internal static readonly VehicleControl Eject = new("eject", Keys.End, 0);
    internal static readonly VehicleControl[] Controls = [FireComputer, CorrectLeft, CorrectRight, Driver, Gunner, Commander, CrewSeat, Exit, Ignition, Forward, Reverse,
        Brake, TurnAround, Ammunition, OpticMode, TargetLock, Rangefinder, RangeIncrease, RangeDecrease, RangeClear,
        Hatch, MachineGunReload, Smoke, Launcher, RadioMode, RadioChannel, TurretLeft, TurretRight, MachineGunFire, CoaxialFire, Charge, Trajectory,
        PedalLeft, PedalRight, LandingGear, Stabilization, Eject, MfdPage, CockpitCursor, MasterCaution, WeaponSelect, Flares, Chaff, RadarPower, Heater, Parking, Lamps, Horn];

    private static bool mounted;
    private static FloatSetting hud, shake, optics, engine, weapon, radio, cabinVoice, bark, environment, flash;
    private static IntSetting effects, mesh, shadow, language;
    private static BooleanSetting turning, barks, subtitles, simulationControls;

    internal static float HudScale => Number(hud, 1, .65f, 1.4f);
    internal static float ShakeStrength => Number(shake, 1, 0, 2);
    internal static float OpticStrength => Number(optics, 1, 0, 1);
    internal static float EngineVolume => Number(engine, 1, 0, 2);
    internal static float WeaponVolume => Number(weapon, 1, 0, 2);
    internal static float RadioVolume => Number(radio, 1, 0, 2);
    internal static float CabinVoice => Number(cabinVoice, 1, 0, 1);
    internal static float BarkVolume => Number(bark, 1, 0, 2);
    internal static float EnvironmentVolume => Number(environment, 1, 0, 2);
    internal static float FlashStrength => Number(flash, 1, 0, 1);
    internal static int EffectsQuality => Math.Clamp(effects?.Value ?? 2, 0, 2);
    internal static int MeshQuality => Math.Clamp(mesh?.Value ?? 2, 0, 2);
    internal static int ShadowQuality => Math.Clamp(shadow?.Value ?? 2, 0, 2);
    internal static bool MeshTurning => turning?.Value ?? true;
    internal static bool Barks => barks?.Value ?? true;
    internal static bool Subtitles => subtitles?.Value ?? true;
    internal static bool SimulationControls => simulationControls?.Value ?? true;
    internal static bool Russian => (language?.Value ?? 0) switch
    { 1 => true, 2 => false, _ => GameSettings.CurrentConfig.Language.Value == "Russian" };

    private static float Number(FloatSetting setting, float fallback, float minimum, float maximum)
    { float value = setting?.Value ?? fallback; return float.IsFinite(value) ? Math.Clamp(value, minimum, maximum) : fallback; }

    private static LocalizedString Label(string name) =>
        TextManager.Get($"bov.setting.{name}").Fallback(TextManager.Get($"bov.{name}").Fallback(name));

    internal static void Mount(ISettingsService settings)
    {
        if (mounted || settings == null) return;
        mounted = true;
        foreach (VehicleControl control in Controls)
        {
            VehicleControl captured = control;
            var setting = new VehicleControlSetting(("bov_" + control.Name).ToIdentifier(), control.DefaultBinding, Label(control.Name), () => VehicleBindingConflicts.ReportOne(captured));
            settings.RegisterSetting(setting);
            control.Setting = setting;
        }
        hud = RegFloat(settings, "hudScale", 1f, 0.65f, 1.4f, 0.05f);
        shake = RegFloat(settings, "shakeStrength", 1f, 0f, 2f, 0.1f);
        optics = RegFloat(settings, "opticStrength", 1f, 0f, 1f, 0.1f);
        effects = RegInt(settings, "effectsQuality", 2, 0, 2);
        mesh = RegInt(settings, "meshQuality", 2, 0, 2);
        shadow = RegInt(settings, "shadowQuality", 2, 0, 2);
        turning = RegBool(settings, "meshTurning", true);
        engine = RegFloat(settings, "engineVolume", 1f, 0f, 2f, 0.1f);
        weapon = RegFloat(settings, "weaponVolume", 1f, 0f, 2f, 0.1f);
        radio = RegFloat(settings, "radioVolume", 1f, 0f, 2f, 0.1f);
        cabinVoice = RegFloat(settings, "cabinVoice", 1f, 0f, 1f, 0.1f);
        bark = RegFloat(settings, "barkVolume", 1f, 0f, 2f, 0.1f);
        environment = RegFloat(settings, "environmentVolume", 1f, 0f, 2f, 0.1f);
        flash = RegFloat(settings, "flashStrength", 1f, 0f, 1f, 0.1f);
        barks = RegBool(settings, "barks", true);
        subtitles = RegBool(settings, "subtitles", true);
        simulationControls = RegBool(settings, "simulationControls", true);
        language = RegInt(settings, "language", 0, 0, 2);
    }

    private static FloatSetting RegFloat(ISettingsService s, string name, float def, float min, float max, float step)
    {
        var setting = new FloatSetting(("bov_" + name).ToIdentifier(), def, Label(name))
        { Range = new Vector2(min, max), StepValue = step, UseSlider = true, ShowInUI = true, SyncMode = SettingSyncMode.NoSync };
        s.RegisterSetting(setting);
        return setting;
    }

    private static IntSetting RegInt(ISettingsService s, string name, int def, int min, int max)
    {
        var setting = new IntSetting(("bov_" + name).ToIdentifier(), def, Label(name))
        { Range = new Point(min, max), StepValue = 1, ShowInUI = true, SyncMode = SettingSyncMode.NoSync };
        s.RegisterSetting(setting);
        return setting;
    }

    private static BooleanSetting RegBool(ISettingsService s, string name, bool def)
    {
        var setting = new BooleanSetting(("bov_" + name).ToIdentifier(), def, Label(name))
        { ShowInUI = true, SyncMode = SettingSyncMode.NoSync };
        s.RegisterSetting(setting);
        return setting;
    }

    internal static void Dispose()
    {
        mounted = false;
        foreach (VehicleControl control in Controls) control.Setting = null;
        hud = shake = optics = engine = weapon = radio = cabinVoice = bark = environment = flash = null;
        effects = mesh = shadow = language = null;
        turning = barks = subtitles = simulationControls = null;
    }
}

internal static class VehicleBindingConflicts
{
    internal static void ReportOne(VehicleControl control)
    {
        if (control == null || (control.Value.Key == Keys.None && control.Value.MouseButton == MouseButton.None)) return;
        foreach (var native in GameSettings.CurrentConfig.KeyMap.Bindings)
            if (control.Matches(native.Value))
                ModLog.Message("Vostok Vehicles: " + control.Name + " / " + native.Key + " -> " + control +
                    (VehicleClientSettings.Russian ? ". В технике приоритет имеет действие экипажа." : ". Crew action takes priority while seated."));
    }
}

using System.Text.Json.Serialization;

namespace Luma.Core;

public enum Effect { Solid, Breathe, Fade, Spectrum }
public enum OutputKind { Auto, Aura, AuraSdk, Colorful, Nvidia, OpenRgb, Windows, Preview, Ene, Fusion, SteelSeries,
    AuraAddressable, Mystic, Nzxt, Polychrome, Corsair, Chroma, Logitech, UniHub, Wooting, Keychron, Kraken, Wled }
[Flags]
public enum UsbLighting
{
    None = 0, Mystic = 1, Nzxt = 2, Polychrome = 4, Corsair = 8, SteelExtra = 16, Chroma = 32, Logitech = 64,
    UniHub = 128, Wooting = 256, Keychron = 512, Kraken = 1024
}
public enum Appearance { System, Light, Dark }
public enum ColorOrder { RGB, GRB, BRG, BGR, RBG, GBR }
public enum ScreenFace { Monitor, Clock, Picture, Motion }

public sealed record ScreenSettings
{
    public bool Enabled { get; init; }
    public ScreenFace Face { get; init; }
    public int Angle { get; init; }
    public int Brightness { get; init; } = 90;
    public bool FollowPower { get; init; } = true;
    public bool DirectCpu { get; init; }
    public bool FitImage { get; init; }
    public string? ImageHash { get; init; }
    public string? ClipHash { get; init; }
    public bool Overlay { get; init; }
    public bool Loop { get; init; } = true;
    public int SpeedPercent { get; init; } = 100;
    public int UpdateSeconds { get; init; } = 2;

    public void Validate()
    {
        if (!Enum.IsDefined(Face) || Angle is not (0 or 90 or 180 or 270) || Brightness is < 0 or > 100 ||
            ImageHash != null && (ImageHash.Length != 64 || !ImageHash.All(char.IsAsciiHexDigit)) ||
            ClipHash != null && (ClipHash.Length != 64 || !ClipHash.All(char.IsAsciiHexDigit)) ||
            Face == ScreenFace.Picture && ImageHash == null || Face == ScreenFace.Motion && ClipHash == null ||
            UpdateSeconds is not (1 or 2 or 3 or 5 or 10) || SpeedPercent is not (50 or 75 or 100 or 125 or 150 or 200))
            throw new InvalidDataException("水冷屏设置无效。");
    }
}

public sealed record Scene(string Name, Rgb Color, Rgb Secondary, Effect Effect, int Brightness, int Speed)
{
    public const int MaxName = 32;
    public static readonly Scene Default = new("冰川蓝", new(86, 183, 255), new(165, 117, 255), Effect.Solid, 75, 45);

    public bool SameLighting(Scene other) => Color == other.Color && Secondary == other.Secondary &&
        Effect == other.Effect && Brightness == other.Brightness && Speed == other.Speed;

    public Scene Validate()
    {
        if (!ValidName(Name)) throw new InvalidDataException($"名称应为 1 至 {MaxName} 个字符。");
        if (Brightness is < 0 or > 100) throw new InvalidDataException("亮度应在 0 到 100 之间。");
        if (Speed is < 1 or > 100) throw new InvalidDataException("速度应在 1 到 100 之间。");
        if (!Enum.IsDefined(Effect)) throw new InvalidDataException("未知的灯效。");
        return this;
    }

    public static bool ValidName(string? name) => !string.IsNullOrWhiteSpace(name)
        && name.Length <= MaxName && !name.Any(char.IsControl);
}

public sealed record Preset(Guid Id, Scene Scene);

public sealed record ScheduleRule(Guid Id, string Name, bool Enabled, int Days, TimeOnly Start, TimeOnly End,
    Guid? PresetId, int? Brightness = null)
{
    public const int Weekdays = 31, Weekend = 96, Daily = 127;
    public static int DayBit(DayOfWeek day) => 1 << (((int)day + 6) % 7);

    // The selected day is always the day the interval starts. End is exclusive.
    public bool Includes(DateTime time)
    {
        if (!Enabled || Start == End) return false;
        var clock = TimeOnly.FromDateTime(time);
        var startsToday = (Days & DayBit(time.DayOfWeek)) != 0;
        if (Start < End) return startsToday && clock >= Start && clock < End;
        var startedYesterday = (Days & DayBit((DayOfWeek)(((int)time.DayOfWeek + 6) % 7))) != 0;
        return (startsToday && clock >= Start) || (startedYesterday && clock < End);
    }
}

public sealed record Preferences
{
    public const int MaxPresets = 96;
    public const int MaxRules = 48;

    // Loading a blank or partially overwritten JSON file must never silently activate a device.
    [JsonRequired] public int Version { get; init; } = 1;
    [JsonRequired] public bool Power { get; init; } = true;
    [JsonRequired] public Scene Current { get; init; } = Scene.Default;
    [JsonRequired] public Preset[] Presets { get; init; } = FactoryPresets();
    [JsonRequired] public ScheduleRule[] Rules { get; init; } = [];
    public bool ScheduleEnabled { get; init; } = true;
    public DateTime? OverrideUntil { get; init; }
    public DateTimeOffset? SleepAt { get; init; }
    public bool IdleEnabled { get; init; } = true;
    public int IdleMinutes { get; init; } = 10;
    public int IdleBrightness { get; init; }
    public bool LockOff { get; init; } = true;

    public Appearance Theme { get; init; } = Appearance.System;
    public bool CloseToTray { get; init; } = true;
    public bool OffOnExit { get; init; }
    public bool ReduceMotion { get; init; }
    [JsonRequired] public OutputKind Output { get; init; } = OutputKind.Auto;
    public int SdkPort { get; init; } = 6742;
    // Only device preferences can enable LAN output. A scene has no destination.
    public string? WledAddress { get; init; }
    public bool OpenRgbMemoryOnly { get; init; }
    // Automatic discovery is by controller capabilities, never a retail SKU.
    // False opts out of probing the primary SMBus even when elevated.
    public bool? DirectMemory { get; init; }
    public bool DirectFusion { get; init; }
    public bool DirectAddressable { get; init; }
    public bool DirectSteelSeries { get; init; }
    public UsbLighting DirectUsb { get; init; }
    public int CorsairLeds { get; init; } = 60;
    public Hardware.UniFanLayout UniFans { get; init; }
    // This value intentionally excludes colours, media and timing settings.
    internal (bool Fusion, bool Addressable, bool Steel, UsbLighting Extra, bool ReserveMsi) UsbScan =>
        (DirectFusion, DirectAddressable, DirectSteelSeries, DirectUsb, PreserveMsiBoard == true);
    internal bool SameSteelSelection(Preferences other) =>
        DirectSteelSeries == other.DirectSteelSeries && ((DirectUsb ^ other.DirectUsb) & UsbLighting.SteelExtra) == 0;
    internal bool MysticEnabled => (DirectUsb & UsbLighting.Mystic) != 0 && PreserveMsiBoard != true;
    internal bool? ReserveMsiForSdk => MysticEnabled ? true : PreserveMsiBoard;
    internal Preferences SetUsb(UsbLighting flag, bool enable) => this with
    {
        DirectUsb = enable ? DirectUsb | flag : DirectUsb & ~flag,
        // Leaving direct mode must not hand the board to an SDK by surprise.
        PreserveMsiBoard = flag == UsbLighting.Mystic ? enable ? null : true : PreserveMsiBoard
    };
    // Auto protects a fresh companion's zero-length Mystic Light 761 layout.
    // An existing SDK can already have a working layout, so keep its previous policy.
    public bool? PreserveMsiBoard { get; init; }
    public bool StartHardwareEngine { get; init; }
    public ScreenSettings Screen { get; init; } = new();
    public int HeaderLeds { get; init; } = 120;
    public ColorOrder Order { get; init; } = ColorOrder.RGB;
    public string[] Excluded { get; init; } = [];

    public static Preset[] FactoryPresets() =>
    [
        new(new("caaf01ec-2a36-43e3-9f58-c6f18cb63001"), Scene.Default),
        new(new("caaf01ec-2a36-43e3-9f58-c6f18cb63002"), new("落日余晖", new(255, 149, 83), new(244, 83, 137), Effect.Fade, 68, 28)),
        new(new("caaf01ec-2a36-43e3-9f58-c6f18cb63003"), new("暮色紫", new(172, 126, 255), new(108, 124, 255), Effect.Breathe, 52, 38)),
        new(new("caaf01ec-2a36-43e3-9f58-c6f18cb63004"), new("薄荷海岸", new(65, 237, 190), new(66, 160, 255), Effect.Fade, 60, 24)),
        new(new("caaf01ec-2a36-43e3-9f58-c6f18cb63005"), new("暖白阅读", new(255, 219, 168), new(255, 174, 95), Effect.Solid, 42, 45)),
        new(new("caaf01ec-2a36-43e3-9f58-c6f18cb63006"), new("极光漫游", new(99, 150, 255), new(255, 124, 216), Effect.Spectrum, 65, 26))
    ];

    // Native extensions share Auto with other outputs. Keep the public
    // drop-down and persisted settings on the same explicit allowlist.
    internal static bool Selectable(OutputKind kind) => kind is
        OutputKind.Auto or OutputKind.Aura or OutputKind.AuraSdk or OutputKind.Colorful or OutputKind.Nvidia or
        OutputKind.OpenRgb or OutputKind.Windows or OutputKind.Preview or OutputKind.Ene or OutputKind.Fusion or
        OutputKind.SteelSeries or OutputKind.AuraAddressable;

    public Preferences Validate()
    {
        if (Version != 1) throw new InvalidDataException("当前版本无法读取这份设置。");
        if (Current is null || Presets is null || Rules is null || Excluded is null
            || Presets.Length > MaxPresets || Rules.Length > MaxRules
            || IdleMinutes is < 1 or > 240 || IdleBrightness is < 0 or > 100
            || HeaderLeds is < 1 or > 240 || SdkPort is < 1 or > 65535
            || WledAddress != null && !Hardware.WledProtocol.PrivateAddress(WledAddress)
            || !Enum.IsDefined(Theme) || !Selectable(Output) || !Enum.IsDefined(Order)
            || (DirectUsb & ~(UsbLighting.Mystic | UsbLighting.Nzxt | UsbLighting.Polychrome | UsbLighting.Corsair |
                UsbLighting.SteelExtra | UsbLighting.Chroma | UsbLighting.Logitech | UsbLighting.UniHub |
                UsbLighting.Wooting | UsbLighting.Keychron | UsbLighting.Kraken)) != 0
            || !UniFans.Valid || (DirectUsb & UsbLighting.UniHub) != 0 && UniFans == default
            || CorsairLeds is < 1 or > Hardware.CorsairProtocol.Limit
            || Excluded.Length > 512 || Excluded.Any(id => string.IsNullOrEmpty(id) || id.Length > 256))
            throw new InvalidDataException("设置值超出范围。");
        if (Screen == null) throw new InvalidDataException("水冷屏设置无效。");
        Screen.Validate();
        Current.Validate();
        var ids = new HashSet<Guid>();
        foreach (var entry in Presets)
        {
            if (entry?.Scene is null || entry.Id == Guid.Empty || !ids.Add(entry.Id))
                throw new InvalidDataException("场景数据不完整或重复。");
            entry.Scene.Validate();
        }
        var ruleIds = new HashSet<Guid>();
        foreach (var rule in Rules)
        {
            if (rule is null || rule.Id == Guid.Empty || !ruleIds.Add(rule.Id) || !Scene.ValidName(rule.Name)
                || rule.Start == rule.End || rule.Days is < 1 or > 127 || rule.Brightness is < 0 or > 100
                || (rule.PresetId is Guid id && !ids.Contains(id)))
                throw new InvalidDataException("定时规则无效或引用的场景不存在。");
        }
        // Accept old profiles without ever relaunching the optional companion.
        return StartHardwareEngine ? this with { StartHardwareEngine = false } : this;
    }
}

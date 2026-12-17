using Microsoft.Win32;
using System.Text;
using Luma.Windows.Hardware;

namespace Luma.Windows.Services;

// Run only when a user requests a diagnostic snapshot. The service names below are
// fixed and only the numeric Start value can leave the registry reader. No path,
// executable arguments, user profile contents or arbitrary value names are read.
internal sealed record ControlEvidence(string[] Services, AuraProfile Aura, PawnLibrary? Library = null)
{
    private static readonly (string Name, string Label)[] ServicesOfInterest =
    [
        ("OpenRGB", "OpenRGB"), ("OpenRGBService", "OpenRGBService"),
        ("PawnIO", "PawnIO"), ("SignalRgb.Service", "SignalRGB"),
        ("LightingService", "华硕 Aura"), ("iGameCenterService", "iGame Center"),
        ("Mystic_Light_Service", "微星 Mystic Light"),
        ("GvLedService", "技嘉 RGB Fusion"), ("SteelSeriesGG", "SteelSeries GG")
    ];

    private static int? Startup(string name)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + name);
            return key?.GetValue("Start", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as int?;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or
            System.Security.SecurityException) { return null; }
    }

    internal static ControlEvidence Inspect() =>
        Read(Startup, AuraProfile.Read()) with { Library = PawnBus.InspectLibrary() };

    internal static string LibraryLabel(PawnLibrary? state) => state switch
    {
        PawnLibrary.Missing => "缺少接口库",
        PawnLibrary.Unreadable => "接口库不可读",
        PawnLibrary.Different => "接口库与清单不匹配",
        PawnLibrary.Verified => "接口库已校验",
        _ => "接口库未检测"
    };

    internal static ControlEvidence Read(Func<string, int?> startup, AuraProfile aura)
    {
        var entries = new List<string>();
        foreach (var (name, label) in ServicesOfInterest)
        {
            string? mode = startup(name) switch
            {
                0 or 1 => "系统启动", 2 => "自动", 3 => "手动", 4 => "已禁用", _ => null
            };
            if (mode != null) entries.Add($"{label}（{mode}）");
        }
        return new([.. entries], aura);
    }

    internal void Append(StringBuilder text)
    {
        if (Services.Length > 0)
            text.AppendLine("本机服务启动设置  " + string.Join("、", Services));
        if (Library != null)
            text.AppendLine($"PawnIO {ComponentStore.Driver.Version} x64  ·  {LibraryLabel(Library)}");
        if (Aura.Preset != AuraPreset.Unknown || Aura.GroupDisabled)
        {
            var preset = Aura.Preset switch { AuraPreset.Dark => "关闭", AuraPreset.Static => "恒亮", _ => "未知" };
            text.AppendLine("华硕上次保存的灯效  " + preset + (Aura.GroupDisabled ? "  ·  同步组已关" : ""));
        }
    }
}

using System.Globalization;
using Luma.Core.Hardware;
using Luma.Windows.Services;
using static Luma.Windows.Controls.Elements;

namespace Luma.Windows.Pages;

internal sealed partial class DevicesPage
{
    private void AddHeaderControls(DeviceReport report)
    {
        var boards = Session.ConfigurableBoards(report).ToArray();
        if (boards.Length == 0 && !report.Devices.Any(Session.IsHeader)) return;
        var panel = new StackPanel();
        foreach (var board in boards)
        {
            var settings = Button("设置灯口", "Settings", () => EditHeaderLengths(board));
            settings.IsEnabled = Model.CanConfigureHeaders;
            var sizes = string.Join("   ·   ", board.Headers.Select(h =>
                $"{HardwareSummary.Connector(board, h)} {(h.Count == 0 ? "未启用" : $"{h.Count} 颗")}"));
            var title = boards.Length > 1 ? board.Name + "  ·  ARGB" :
                board.Detail == "ASUS" ? "主板 ARGB 接口" : HardwareSummary.BoardVendor(board) + "主板灯口";
            panel.Children.Add(Row("Strip", title, sizes, settings));
            panel.Children.Add(Line());
        }

        var active = Model.HeaderTest != HeaderPhase.None;
        var test = Button(active ? "结束测试" : "测试风扇灯", "Fan", () => Model.TestHeaders(!active));
        test.IsEnabled = active || Model.CanTestHeaders;
        string[] labels = ["1 红", "2 绿", "3 蓝", "4 黄"];
        if (boards is [{ Detail: "MSI" or "Gigabyte" } single])
            foreach (var h in single.Headers)
                labels[h.Number - 1] = $"{HardwareSummary.Connector(single, h)} {labels[h.Number - 1][^1]}";
        var legend = string.Join("、", Session.EnabledHeaders(report, Settings.Excluded)
            .Where(i => i is >= 1 and <= 4).Distinct().Order().Select(i => labels[i - 1]));
        var hint = Model.HeaderTest switch
        {
            HeaderPhase.Colors => $"接口 {legend}。保持 30 秒，随后熄灭 10 秒。",
            HeaderPhase.Dark => "熄灯测试中，10 秒后恢复。",
            _ when test.IsEnabled => $"接口 {legend}  ·  40 秒后自动恢复",
            _ when boards.Length > 0 && boards.All(d => d.Headers.All(h => h.Count == 0)) =>
                "先启用已接线的灯口，再测试风扇或灯带是否跟随主板。",
            _ => "请开灯并启用至少一个 ARGB 接口。空闲或锁屏期间暂停测试。"
        };
        panel.Children.Add(Row("Fan", active ? "正在定位 ARGB 接口" : "风扇灯与灯带", hint, test));
        _stack.Children.Add(Card(panel, new(17, 12, 17, 12)));
    }

    private void EditHeaderLengths(LightDevice device)
    {
        var prompt = new Prompt(_window, "设置 ARGB 灯口", "保存并重新连接", 478);
        prompt.Body.Children.Add(Text(device.Name, "Heading"));
        prompt.Body.Children.Add(Text(
            "按各接口串联的灯珠数填写。填 0 停止发送该口的颜色。仅想关灯时，请用主板的分区开关。",
            "Hint", new(0, 6, 0, 14)));
        var inputs = new List<TextBox>();
        foreach (var header in device.Headers)
        {
            var name = device.Detail == "ASUS" ? $"ARGB 接口 {header.Number}" : HardwareSummary.Connector(device, header);
            var input = Input($"{name} 灯珠数", header.Count.ToString(CultureInfo.InvariantCulture), 3, 80);
            input.GotKeyboardFocus += (_, _) => input.SelectAll();
            inputs.Add(input);
            var row = Row("Strip", name, $"0 到 {header.Maximum} 颗", input);
            row.Margin = new(0, 5, 0, 5);
            prompt.Body.Children.Add(row);
        }
        prompt.InitialFocus = inputs[0];
        if (device.Detail == "ASUS" && device.Headers.Any(h => h.Count == 0))
        {
            var fill = Button($"空灯口填入 {Settings.HeaderLeds} 颗", "", () =>
            {
                for (int i = 0; i < inputs.Count; i++)
                    if (inputs[i].Text.Trim() is "0" or "")
                        inputs[i].Text = Math.Min(Settings.HeaderLeds, device.Headers[i].Maximum)
                            .ToString(CultureInfo.InvariantCulture);
            }, "Quiet");
            fill.HorizontalAlignment = HorizontalAlignment.Left;
            fill.Margin = new(0, 8, 0, 0);
            prompt.Body.Children.Add(fill);
        }
        string store = Model.Engine?.Running == true ? "本次引擎使用临时配置，退出后需重新设置。"
            : "长度保存在 OpenRGB 中。";
        prompt.Body.Children.Add(Text(store + (device.Detail == "Gigabyte" ? "更改长度可能更新控制器的灯珠数量。" : "") + "保存时灯效会短暂停顿。",
            "Hint", new(0, 12, 0, 0)));

        var changes = new HeaderLength[device.Headers.Length];
        prompt.Validate = () =>
        {
            if (!Model.CanConfigureHeaders || !Session.ConfigurableBoards(Model.Report).Any(d =>
                    d.Id == device.Id && d.Headers.SequenceEqual(device.Headers)))
                return "设备或连接状态已改变，请取消并重新打开灯口设置。";
            for (int i = 0; i < inputs.Count; i++)
            {
                var header = device.Headers[i];
                if (!int.TryParse(inputs[i].Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int count)
                    || count < 0 || count > header.Maximum)
                {
                    inputs[i].Focus();
                    return $"{HardwareSummary.Connector(device, header)} 需要 0 到 {header.Maximum} 之间的整数。";
                }
                changes[i] = new(header.Zone, header.Number, header.Count, count);
            }
            return null;
        };
        if (prompt.ShowDialog() == true) Model.ConfigureHeaders(device.Id, changes);
    }
}

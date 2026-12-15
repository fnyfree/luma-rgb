using System.Text;
using System.Text.Json;

namespace Luma.Tests;

internal static class Files
{
    private static ImportedScenes Parse(string value) => SceneFile.Parse(Encoding.UTF8.GetBytes(value));

    public static void Register(Action<string, Action> test)
    {
        test("All shipped examples parse and round-trip in the native format", () =>
        {
            var root = Path.Combine(AppContext.BaseDirectory, "examples");
            var files = Directory.GetFiles(root);
            Equal(4, files.Length);
            foreach (var path in files)
            {
                var example = SceneFile.Read(path).Scenes;
                var expected = Path.GetExtension(path) == ".hex" ? 6 : Path.GetFileName(path) == "桌面灯光.json" ? 3 : 1;
                Equal(expected, example.Length);
                True(example.SequenceEqual(SceneFile.Parse(SceneFile.Export(example)).Scenes));
            }
            var deep = SceneFile.Read(Path.Combine(root, "桌面灯光.json")).Scenes[1];
            Equal("静谧深海", deep.Name);
            Equal(48, deep.Brightness);
            Equal(Rgb.Parse("2686ff"), deep.Color);
        });
        test("Export keys, limits and effects match the published JSON schema", () =>
        {
            using var schema = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "scene.schema.json")));
            using var output = JsonDocument.Parse(SceneFile.Export(Preferences.FactoryPresets().Select(p => p.Scene)));
            var json = output.RootElement;
            var definition = schema.RootElement;
            void CheckKeys(JsonElement rules, JsonElement data) =>
                True(rules.GetProperty("required").EnumerateArray().Select(k => k.GetString()).Order()
                    .SequenceEqual(data.EnumerateObject().Select(p => p.Name).Order()));
            CheckKeys(definition, json);
            var props = definition.GetProperty("properties");
            Equal(props.GetProperty("format").GetProperty("const").GetString(), json.GetProperty("format").GetString());
            Equal(props.GetProperty("version").GetProperty("const").GetInt32(), json.GetProperty("version").GetInt32());
            var scenes = props.GetProperty("scenes");
            Equal(Preferences.MaxPresets, scenes.GetProperty("maxItems").GetInt32());
            var scene = scenes.GetProperty("items");
            var fields = scene.GetProperty("properties");
            Equal(Scene.MaxName, fields.GetProperty("name").GetProperty("maxLength").GetInt32());
            var effects = fields.GetProperty("effect").GetProperty("enum").EnumerateArray().Select(e => e.GetString()).ToArray();
            foreach (var item in json.GetProperty("scenes").EnumerateArray())
            {
                CheckKeys(scene, item);
                True(effects.Contains(item.GetProperty("effect").GetString()));
            }
        });
        test("Export and reimport Chinese names, Unicode and gradients", () =>
        {
            var scenes = Preferences.FactoryPresets().Select(p => p.Scene).Append(
                Scene.Default with { Name = "光 · 海 🌊 & <蓝>", Effect = Effect.Fade, Brightness = 0 }).ToArray();
            var bytes = SceneFile.Export(scenes);
            True(SceneFile.Parse(bytes).Scenes.SequenceEqual(scenes));
            True(!Encoding.UTF8.GetString(bytes).Contains("sdkPort", StringComparison.Ordinal));
        });
        test("Compact JSON and UTF-8 BOM", () =>
        {
            var result = Parse("\uFEFF  {\"color\":[12,34,56],\"speed\":1,\"brightness\":99,\"effect\":\"FADE\"}");
            var item = result.Scenes.Single();
            Equal("#0C2238", item.Name);
            Equal(1, item.Speed);
            Equal(99, item.Brightness);
            Equal(Effect.Fade, item.Effect);
        });
        test("HEX file and JSON palette", () =>
        {
            var lines = Parse("#abc\n#ffffff, #000;112233\r\n\t");
            var array = Parse("""["#abc", "#ffffff", "#000", "112233"]""");
            True(lines.Scenes.SequenceEqual(array.Scenes));
            Equal(4, lines.Scenes.Length);
            Equal(Rgb.Black, lines.Scenes[2].Color);
        });
        test("WLED state and numbered presets skip playlists", () =>
        {
            var state = Parse("""{"bri":128,"seg":[{"col":[[15,20,25,40],[55,60,99,0]]}]}""");
            Equal(new Rgb(15, 20, 25), state.Scenes.Single().Color);
            Equal(50, state.Scenes[0].Brightness);
            Equal(new Rgb(55, 60, 99), state.Scenes[0].Secondary);
            var multi = Parse("""{"0":{},"1":{"n":"Test","seg":{"col":["ABCDEF"]}},"2":{"playlist":{}}}""");
            Equal("Test", multi.Scenes.Single().Name);
            Equal(Rgb.Parse("#ABCDEF"), multi.Scenes[0].Color);
        });
        test("SignalRGB link imports colors without following the URL", () =>
        {
            var scene = Parse("signalrgb://effect/apply/Dream%20Blue?color1=%2301ABCD&color2=123&speed=3").Scenes.Single();
            Equal("Dream Blue", scene.Name);
            Equal(Rgb.Parse("01ABCD"), scene.Color);
            Equal(Rgb.Parse("123"), scene.Secondary);
            Equal(Effect.Fade, scene.Effect);
            Throws<InvalidDataException>(() => Parse("signalrgb://effect/apply/NoColor?speed=1"));
            Throws<InvalidDataException>(() => Parse("signalrgb://other/apply/different?color=112233"));
        });
        test("Public SignalRGB share links skip speed fields and never accept arbitrary hosts", () =>
        {
            var scene = Parse("https://go.signalrgb.com/app/effect/apply/Stars+%2B+Sky?colorCycleSpeed=100&LeftColor=%23FF5600&rightColour=#0088cc&lastColor=fff").Scenes.Single();
            Equal("Stars + Sky", scene.Name);
            Equal(Rgb.Parse("FF5600"), scene.Color);
            Equal(Rgb.Parse("0088cc"), scene.Secondary);
            Equal(Effect.Fade, scene.Effect);
            foreach (var input in new[] { "https://go.signalrgb.com.evil.invalid/app/effect/apply/abc?color=fff",
                "https://go.signalrgb.com/app/effect/install/abc?color=fff",
                "signalrgb://x@effect/apply/abc?color=123", "signalrgb://effect/apply/?color=fff",
                "signalrgb://effect/apply/abc?colorSpeed=100" })
                Throws<InvalidDataException>(() => Parse(input));
        });
        test("Malformed files and executable content fail closed", () =>
        {
            string[] inputs = ["", " ", "[]", "{}", "<script>alert(1)</script>", "javascript:alert('x')",
                "https://example.org/a", "#qwer", "{\"color\":\"xyz\"}",
                """{"color":"#aaa","brightness":-1}""", """{"color":"#aaa","speed":101}""",
                """{"color":"#aaa","effect":"1"}""", """{"color":"#fff","effect":"wat"}""",
                """{"color":"#000","color":"#fff"}""", """{"color":null}""",
                """{"color":[0,1,256]}""", """{"name":"\n","color":"fff"}""",
                """{"format":"luma-rgb","version":2,"scenes":[]}""",
                """{"format":"other","scenes":[{"color":"aaa"}]}""",
                """{"format":"luma-rgb","color":"#123"}""",
                """[{"color":"#fff"}, {"missing":"#ddd"}]""",
                """{"seg":[{"col":[]}]}""", """{"1":{"seg":{"col":["ff00ff"]},"bri":99999}}""",
                new string('[', 25) + new string(']', 25)];
            foreach (var input in inputs) Throws<InvalidDataException>(() => Parse(input));
            Throws<InvalidDataException>(() => SceneFile.Parse([0xC0, 0xAF]));
        });
        test("File and scene count limits", () =>
        {
            Throws<InvalidDataException>(() => SceneFile.Parse(new byte[JsonFormat.MaxFileSize + 1]));
            Throws<InvalidDataException>(() => SceneFile.Export([]));
            Throws<InvalidDataException>(() => SceneFile.Export(Enumerable.Repeat(Scene.Default, Preferences.MaxPresets + 1)));
            var input = string.Join(',', Enumerable.Repeat("#1243ad", Preferences.MaxPresets));
            Equal(Preferences.MaxPresets, Parse(input).Scenes.Length);
            Throws<InvalidDataException>(() => Parse(input + ",#000"));
        });
        test("Random malformed inputs never escape as unexpected exceptions", () =>
        {
            var random = new Random(901);
            for (int i = 0; i < 3000; i++)
            {
                var bytes = new byte[random.Next(1, 700)];
                random.NextBytes(bytes);
                if (i % 2 != 0) for (var j = 0; j < bytes.Length; j++) bytes[j] = (byte)(bytes[j] % 127);
                try { SceneFile.Parse(bytes); } catch (InvalidDataException) { }
            }
        });
        test("Preferences reject invalid ranges, IDs and missing references", () =>
        {
            var ok = new Preferences();
            var rule = new ScheduleRule(Guid.NewGuid(), "Test", true, 127, new(7, 0), new(9, 0), ok.Presets[0].Id);
            var withRule = ok with { Rules = [rule] };
            withRule.Validate();
            var invalid = new[] { ok with { Version = 2 }, ok with { HeaderLeds = 0 }, ok with { Order = (ColorOrder)99 },
                ok with { IdleMinutes = 0 }, ok with { IdleBrightness = -1 }, ok with { SdkPort = 65536 },
                ok with { Presets = [ok.Presets[0], ok.Presets[0]] }, ok with { Presets = [null!] },
                ok with { Rules = [rule with { Start = rule.End }] }, ok with { Rules = [rule, rule] },
                ok with { Rules = [rule with { Days = 128 }] }, ok with { Rules = [rule with { PresetId = Guid.NewGuid() }] },
                ok with { Rules = [rule with { Brightness = 101 }] }, ok with { Rules = [null!] },
                ok with { Current = null! }, ok with { Current = Scene.Default with { Name = new string('a', 33) } } };
            foreach (var item in invalid) Throws<InvalidDataException>(() => item.Validate());
        });
        test("Atomic settings round trip, backup and recovery without destroying backup", () => WithTemp(folder =>
        {
            var store = new SettingsStore(folder);
            var original = store.Load().Settings;
            var rule = new ScheduleRule(Guid.NewGuid(), "夜间", true, 31, new(23, 15), new(6, 30), original.Presets[1].Id);
            var first = original with
            {
                Output = OutputKind.OpenRgb, Rules = [rule], Excluded = ["a", "b"],
                SleepAt = DateTimeOffset.Now.AddHours(1), Theme = Appearance.Dark
            };
            store.Save(first);
            var result = store.Load();
            Equal(null, result.Notice);
            Equal(first.Current, result.Settings.Current);
            Equal(first.Output, result.Settings.Output);
            Equal(first.Rules[0], result.Settings.Rules.Single());
            True(first.Presets.SequenceEqual(result.Settings.Presets));
            True(first.Excluded.SequenceEqual(result.Settings.Excluded));
            Equal(first.SleepAt, result.Settings.SleepAt);
            store.Save(first with { SdkPort = 4242 });
            File.WriteAllText(store.FilePath, "{bad");
            result = store.Load();
            True(result.Notice != null);
            Equal(6742, result.Settings.SdkPort);
            store.Save(result.Settings);
            True(File.ReadAllText(store.FilePath + ".bak").Contains("6742"));
            Equal("{bad", File.ReadAllText(Directory.GetFiles(folder, "*.invalid-*").Single()));
            Equal(0, Directory.GetFiles(folder, "*.tmp").Length);
        }));
        test("Unrecoverable preferences enter preview mode", () => WithTemp(folder =>
        {
            var store = new SettingsStore(folder);
            foreach (var value in new[] { "null", "{}", """{"version":1}""", """{"output":"unknown"}""", """{"current":null}""",
                """{"rules":[null]}""", """{"presets":null}""", """{"idleMinutes":-2}""" })
            {
                File.WriteAllText(store.FilePath, value);
                var loaded = store.Load();
                True(loaded.Notice != null);
                Equal(OutputKind.Preview, loaded.Settings.Output);
            }
        }));
        test("Blocked profile directories fall back, persist across restarts and preserve backup", () => WithTemp(folder =>
        {
            var denied = Path.Combine(folder, "not-a-directory");
            File.WriteAllText(denied, "unchanged");
            var store = new SettingsStore(denied, denied, Path.Combine(denied, "nested"), folder);
            var initial = store.Load().Settings;
            True(!store.HasData);
            store.Save(initial with { Current = initial.Presets[1].Scene });
            True(store.HasData && store.IsFallback);
            Equal(folder, store.Folder);
            store.Save(initial with { Power = false, CloseToTray = false });
            var reopened = new SettingsStore(denied, folder);
            var saved = reopened.Load();
            True(!saved.Settings.Power && !saved.Settings.CloseToTray && reopened.IsFallback);
            Equal(null, saved.Notice);
            File.WriteAllText(store.FilePath, "<damaged>");
            Equal(initial.Presets[1].Scene, reopened.Load().Settings.Current);
            reopened.Save(initial);
            Equal("unchanged", File.ReadAllText(denied));
            Equal(0, Directory.GetFiles(folder, "*.tmp").Length);
        }));
        test("Newest location wins even after profile permissions return", () => WithTemp(folder =>
        {
            var other = Directory.CreateTempSubdirectory("luma-test-");
            try
            {
                var primary = new SettingsStore(folder);
                primary.Save(new Preferences { Power = true });
                File.SetLastWriteTimeUtc(primary.FilePath, DateTime.UtcNow.AddDays(-1));
                var fallback = new SettingsStore(other.FullName);
                fallback.Save(new Preferences { Power = false });
                var reopened = new SettingsStore(folder, other.FullName);
                True(!reopened.Load().Settings.Power && reopened.IsFallback);
                reopened.Save(new Preferences { SdkPort = 5234 });
                Equal(5234, fallback.Load().Settings.SdkPort);
                Equal(6742, primary.Load().Settings.SdkPort);
            }
            finally
            {
                foreach (var file in other.GetFiles()) file.Delete();
                other.Delete();
            }
        }));
        test("All paths blocked surfaces a real error and allows retry", () => WithTemp(folder =>
        {
            var file = Path.Combine(folder, "blocked");
            File.WriteAllText(file, "keep");
            var store = new SettingsStore(file, Path.Combine(file, "no"));
            try { store.Save(new Preferences()); throw new Exception("Expected write failure."); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            True(!store.HasData);
            Equal("keep", File.ReadAllText(file));
        }));
        test("A rejected save never changes the last valid file", () => WithTemp(folder =>
        {
            var store = new SettingsStore(folder);
            store.Save(new Preferences { SdkPort = 5555 });
            var content = File.ReadAllBytes(store.FilePath);
            Throws<InvalidDataException>(() => store.Save(new Preferences { SdkPort = -1 }));
            True(content.SequenceEqual(File.ReadAllBytes(store.FilePath)));
        }));
    }

    private static void WithTemp(Action<string> run)
    {
        var path = Directory.CreateTempSubdirectory("luma-test-").FullName;
        try { run(path); }
        finally
        {
            if (!Path.GetFullPath(path).StartsWith(Path.GetFullPath(Path.GetTempPath()), StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(path).StartsWith("luma-test-", StringComparison.Ordinal)) throw new IOException();
            foreach (var file in Directory.GetFiles(path)) File.Delete(file);
            Directory.Delete(path);
        }
    }
}

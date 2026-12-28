using System.Text;
using System.Text.Json;

namespace Luma.Tests;

internal static class Files
{
    private static ImportedScenes Parse(string value) => SceneFile.Parse(Encoding.UTF8.GetBytes(value));

    public static void Register(Action<string, Action> test)
    {
        test("Per-family USB settings, sensor opt-in and blackout survive an ordinary restart", () => WithTemp(folder =>
        {
            var all = Enum.GetValues<UsbLighting>().Aggregate(UsbLighting.None, (set, flag) => set | flag);
            var configured = new Preferences
            {
                Output = OutputKind.Auto, Power = false, DirectUsb = all, CorsairLeds = 172,
                UniFans = new(2, 0, 3, 6), Screen = new() { Enabled = true, DirectCpu = true },
                WledAddress = "192.168.10.5"
            };
            new SettingsStore(folder).Save(configured);
            var saved = new SettingsStore(folder).Load();
            True(saved.Notice == null && saved.Settings.MysticEnabled && !saved.Settings.Power);
            Equal(all, saved.Settings.DirectUsb);
            Equal(configured.Screen, saved.Settings.Screen);
            Equal(configured.WledAddress, saved.Settings.WledAddress);
            Equal(configured.CorsairLeds, saved.Settings.CorsairLeds);
            Equal(configured.UniFans, saved.Settings.UniFans);
            var off = configured with { DirectUsb = UsbLighting.None, WledAddress = null };
            new SettingsStore(folder).Save(off);
            var next = new SettingsStore(folder).Load();
            True(next.Notice == null && next.Settings.DirectUsb == UsbLighting.None && next.Settings.WledAddress == null);
        }));
        test("A corrupt main file cannot silently reauthorize a WLED address from backup", () => WithTemp(folder =>
        {
            var store = new SettingsStore(folder);
            var opted = new Preferences { WledAddress = "10.0.0.7", Power = false };
            store.Save(opted);
            store.Save(opted with { WledAddress = null });
            File.WriteAllText(Path.Combine(folder, "settings.json"), "{");
            var recovered = new SettingsStore(folder).Load();
            True(recovered.Notice?.Contains("WLED") == true && !recovered.Settings.Power &&
                recovered.Settings.WledAddress == null);
        }));
        test("Recovery preserves wiring without reinstating revoked direct USB or CPU access", () => WithTemp(folder =>
        {
            var store = new SettingsStore(folder);
            var former = new Preferences
            {
                Power = false, DirectUsb = UsbLighting.Mystic | UsbLighting.UniHub | UsbLighting.Corsair,
                UniFans = new(2, 0, 1, 0), CorsairLeds = 31, Screen = new() { Enabled = true, DirectCpu = true },
                WledAddress = "192.168.2.17"
            };
            store.Save(former);
            store.Save(former with { DirectUsb = UsbLighting.None, PreserveMsiBoard = true,
                Screen = former.Screen with { DirectCpu = false }, WledAddress = null });
            File.WriteAllText(store.FilePath, "{");
            var loaded = new SettingsStore(folder).Load();
            var safe = loaded.Settings.Validate();
            True(safe.DirectUsb == UsbLighting.None && !safe.Screen.DirectCpu && safe.WledAddress == null);
            True(safe.PreserveMsiBoard == true && !safe.Power && safe.Screen.Enabled);
            True(safe.UniFans == former.UniFans && safe.CorsairLeds == former.CorsairLeds);
            True(loaded.Notice?.Contains("USB") == true && loaded.Notice.Contains("CPU") &&
                loaded.Notice.Contains("WLED"));
        }));
        test("Recovering an extra-only manual SteelSeries profile never grants the original receiver", () =>
        {
            foreach (var output in new[] { OutputKind.SteelSeries, OutputKind.Auto })
            foreach (bool original in new[] { false, true })
            foreach (bool extra in new[] { false, true })
                WithTemp(folder =>
                {
                    var before = new Preferences { Output = output, DirectSteelSeries = original, Power = false,
                        DirectUsb = UsbLighting.Chroma | (extra ? UsbLighting.SteelExtra : UsbLighting.None) };
                    var store = new SettingsStore(folder);
                    store.Save(before);
                    var intact = store.Load();
                    True(intact.Notice == null && intact.Settings.Output == output && intact.Settings.DirectUsb == before.DirectUsb);
                    store.Save(new Preferences());
                    File.WriteAllText(store.FilePath, "{");
                    var recovered = store.Load();
                    bool unsafeFallback = output == OutputKind.SteelSeries && extra && !original;
                    Equal(unsafeFallback ? OutputKind.Preview : output, recovered.Settings.Output);
                    True(recovered.Settings.DirectUsb == UsbLighting.None && recovered.Settings.DirectSteelSeries == original &&
                        !recovered.Settings.Power && recovered.Notice?.Contains("赛睿") == unsafeFallback);
                });
        });
        test("An equally recent damaged profile cannot redirect a second directory's manual SteelSeries choice", () =>
            WithTemp(folder => WithTemp(fallback =>
            {
                var primary = new SettingsStore(folder);
                var other = new SettingsStore(fallback);
                other.Save(new Preferences { Output = OutputKind.SteelSeries, DirectUsb = UsbLighting.SteelExtra });
                File.WriteAllText(primary.FilePath, "{");
                File.SetLastWriteTimeUtc(primary.FilePath, File.GetLastWriteTimeUtc(other.FilePath));
                var safe = new SettingsStore(folder, fallback).Load();
                True(safe.Settings.Output == OutputKind.Preview && !safe.Settings.DirectSteelSeries &&
                    safe.Settings.DirectUsb == UsbLighting.None && safe.Notice?.Contains("赛睿") == true);
            })));
        test("A damaged primary tied for newest cannot reactivate the LAN sender from another directory", () => WithTemp(folder =>
        {
            WithTemp(fallback =>
            {
                var primary = new SettingsStore(folder);
                var other = new SettingsStore(fallback);
                other.Save(new Preferences { Power = false, WledAddress = "192.168.4.71" });
                File.WriteAllText(primary.FilePath, "{");
                File.SetLastWriteTimeUtc(primary.FilePath, File.GetLastWriteTimeUtc(other.FilePath));
                var loaded = new SettingsStore(folder, fallback).Load();
                True(loaded.Settings.WledAddress == null && !loaded.Settings.Power &&
                    loaded.Notice?.Contains("WLED") == true);
            });
        }));
        test("All shipped examples parse and round-trip in the native format", () =>
        {
            var root = Path.Combine(AppContext.BaseDirectory, "examples");
            var files = Directory.GetFiles(root);
            Equal(5, files.Length);
            foreach (var path in files)
            {
                var example = SceneFile.Read(path).Scenes;
                var expected = Path.GetExtension(path) == ".hex" ? 6 :
                    Path.GetFileName(path) is "桌面灯光.json" or "OpenRGB.json" ? 3 : 1;
                Equal(expected, example.Length);
                True(example.SequenceEqual(SceneFile.Parse(SceneFile.Export(example)).Scenes));
            }
            var imported = SceneFile.Read(Path.Combine(root, "OpenRGB.json"));
            Equal("OpenRGB", imported.Source);
            Equal(65, imported.Scenes[2].Brightness);
            Equal(Effect.Solid, imported.Scenes[1].Effect);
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
        test("OpenRGB JSON extracts palettes only from active modes, retaining no identifying fields or plug-ins", () =>
        {
            var imported = Parse("""
            {"profile_version":6,"profile_name":"private-profile","base_color":255,
             "plugins":{"action":"private-url"},"controllers":[
              {"serial":"private-serial","location":"private-path","name":"private-model",
               "colors":[0,65280,65280,16711680,255],"active_mode":1,
               "modes":[{"color_mode":2,"colors":[12345]},{"color_mode":1}]},
              {"active_mode":0,"modes":[{"color_mode":3,"colors":[1]}],
               "zones":[{"active_mode":0,"modes":[{"color_mode":2,"colors":[197121,255],
                   "flags":16,"brightness_min":90,"brightness_max":10,"brightness":70}]}]},
              {"active_mode":0,"modes":[{"color_mode":2,"colors":[255]}]},
              {"active_mode":0,"modes":[{"color_mode":1}],"colors":[0,0,0]},
              {"active_mode":0,"modes":[{"color_mode":0}],"colors":[999]}]}
            """);
            var scenes = imported.Scenes;
            Equal(4, scenes.Length);
            Equal(new Rgb(255, 0, 0), scenes[0].Color);
            Equal(new Rgb(0, 255, 0), scenes[1].Color);
            Equal(new Rgb(0, 0, 255), scenes[1].Secondary);
            Equal(new Rgb(1, 2, 3), scenes[2].Color);
            Equal(new Rgb(255, 0, 0), scenes[2].Secondary);
            Equal(25, scenes[2].Brightness);
            Equal(Rgb.Black, scenes[3].Color);
            True(!Encoding.UTF8.GetString(SceneFile.Export(scenes)).Contains("private-"));
        });
        test("Malformed OpenRGB modes, untrusted colors and unsupported revisions fail without partial import", () =>
        {
            const string before = "{\"profile_version\":6,\"profile_name\":\"test\",\"base_color\":1,\"controllers\":[";
            foreach (string body in new[] {
                """{"active_mode":1,"modes":[{"color_mode":1}]}""",
                """{"active_mode":-2,"modes":[{"color_mode":2}]}""",
                """{"active_mode":0,"modes":[{"color_mode":2,"colors":[-1]}]}""",
                """{"active_mode":0,"modes":[{"color_mode":2,"colors":[16777216]}]}""",
                """{"active_mode":0,"modes":[{"color_mode":2,"colors":[1,2,"bad"]}]}""",
                """{"active_mode":0,"modes":[{"color_mode":7}]}""",
                """{"active_mode":0,"modes":[{"color_mode":2,"colors":[0],"flags":16,"brightness":1,"brightness_min":0,"brightness_max":0}]}""",
                """{"active_mode":0,"modes":[{"color_mode":1}],"colors":[{}]}"""
            }) Throws<InvalidDataException>(() => Parse(before + body + "]}"));
            Throws<InvalidDataException>(() => Parse("""{"profile_version":6,"profile_name":"empty"}"""));
            Throws<InvalidDataException>(() => Parse("""{"profile_version":7,"profile_name":"new","base_color":1}"""));
            Throws<InvalidDataException>(() => Parse("OPENRGB_PROFILE\0"));
        });
        test("Migration diagnostic belongs to the chosen settings file and cannot re-enable a legacy engine", () => WithTemp(folder =>
        {
            var store = new SettingsStore(folder);
            store.Save(new Preferences { Power = false });
            var old = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(store.FilePath))!.AsObject();
            old["startHardwareEngine"] = true;
            File.WriteAllText(store.FilePath + ".bak", old.ToJsonString());
            True(!store.Load().Settings.Power && !store.LegacyEngineRequested);
            File.WriteAllText(store.FilePath, old.ToJsonString());
            var loaded = store.Load().Settings;
            True(!loaded.Power && !loaded.StartHardwareEngine && store.LegacyEngineRequested);
            store.Save(loaded);
            True(!store.Load().Settings.StartHardwareEngine && !store.LegacyEngineRequested);
        }));
        test("Older preferences keep automatic MSI protection and both explicit choices survive restart", () => WithTemp(folder =>
        {
            var store = new SettingsStore(folder);
            store.Save(new Preferences { Current = Scene.Default with { Brightness = 37 } });
            var legacy = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(store.FilePath))!.AsObject();
            legacy.Remove("preserveMsiBoard");
            File.WriteAllText(store.FilePath, legacy.ToJsonString());
            var initial = store.Load();
            True(initial.Notice == null && initial.Settings.PreserveMsiBoard == null && initial.Settings.Current.Brightness == 37);
            foreach (bool? value in new bool?[] { false, true, null })
            {
                store.Save(initial.Settings with { PreserveMsiBoard = value });
                Equal(value, new SettingsStore(folder).Load().Settings.PreserveMsiBoard);
            }
        }));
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
        test("A configuration folder we cannot see is never mistaken for a first launch", () => WithTemp(folder =>
        {
            // A directory sitting where the settings file belongs makes the file invisible to
            // existence checks while the open attempt fails with an access error.
            var blocked = Path.Combine(folder, "blocked");
            Directory.CreateDirectory(Path.Combine(blocked, "settings.json"));
            try
            {
                var store = new SettingsStore(blocked);
                var loaded = store.Load();
                True(store.HasData);
                Equal(OutputKind.Preview, loaded.Settings.Output);
                True(loaded.Notice != null);
            }
            finally { Directory.Delete(blocked, true); }
        }));
        test("A locked settings file stays in preview and never seeds the writable fallback", () => WithTemp(folder =>
        {
            var fallback = Path.Combine(folder, "fallback");
            Directory.CreateDirectory(fallback);
            try
            {
                var store = new SettingsStore(folder, fallback);
                store.Save(new Preferences { Power = false, Output = OutputKind.Preview });
                using (File.Open(store.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
                {
                    var loaded = store.Load();
                    True(store.HasData);
                    Equal(OutputKind.Preview, loaded.Settings.Output);
                    True(loaded.Notice != null);
                    Equal(0, Directory.GetFiles(fallback).Length);
                }
                Equal(0, Directory.GetFiles(fallback).Length);
                True(Directory.GetFiles(folder).All(file => Path.GetFileName(file) == "settings.json"));
                var reread = new SettingsStore(folder, fallback).Load();
                True(!reread.Settings.Power && reread.Settings.Output == OutputKind.Preview);
                Equal(null, reread.Notice);
                True(Directory.GetFiles(fallback).Length == 0);
            }
            finally { Directory.Delete(fallback); }
        }));
        test("The no-Replace fallback stages the backup with its original timestamp before publishing", () => WithTemp(folder =>
        {
            var path = Path.Combine(folder, "settings.json");
            JsonFormat.WriteAtomic(path, JsonSerializer.SerializeToUtf8Bytes(
                new Preferences { Power = true, SdkPort = 6001 }, JsonFormat.Options));
            // An unambiguous, explicit past time: the backup must carry it exactly, so a
            // crash after the save can never promote the old file over a newer valid copy.
            var replaced = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(path, replaced);
            JsonFormat.WriteAtomic(path, JsonSerializer.SerializeToUtf8Bytes(
                new Preferences { Power = false, SdkPort = 6002 }, JsonFormat.Options),
                path + ".bak", (_, _, _) => throw NotSupportedReplace());
            Equal(replaced, File.GetLastWriteTimeUtc(path + ".bak"));
            True(File.GetLastWriteTimeUtc(path + ".bak") < File.GetLastWriteTimeUtc(path));
            var loaded = new SettingsStore(folder).Load();
            True(!loaded.Settings.Power);
            Equal(6002, loaded.Settings.SdkPort);
            True(File.ReadAllText(path + ".bak").Contains("6001"));
            Equal(0, Directory.GetFiles(folder, "*.tmp").Length);
        }));
        test("Recovery picks the newest valid copy across directories, not the folder order", () => WithTemp(folder =>
        {
            var other = Directory.CreateTempSubdirectory("luma-test-");
            try
            {
                var first = new SettingsStore(folder);
                first.Save(new Preferences { Power = true });
                File.Copy(first.FilePath, first.FilePath + ".bak");
                File.SetLastWriteTimeUtc(first.FilePath + ".bak", DateTime.UtcNow.AddHours(-3));
                File.WriteAllText(first.FilePath, "{bad");
                File.SetLastWriteTimeUtc(first.FilePath, DateTime.UtcNow);
                var second = new SettingsStore(other.FullName);
                second.Save(new Preferences { Power = false });
                File.SetLastWriteTimeUtc(second.FilePath, DateTime.UtcNow.AddHours(-2));
                var reopened = new SettingsStore(folder, other.FullName);
                var loaded = reopened.Load();
                True(!loaded.Settings.Power && loaded.Notice != null && reopened.IsFallback);
                Equal("{bad", File.ReadAllText(first.FilePath));
                Equal(other.FullName, reopened.Folder);
            }
            finally
            {
                foreach (var file in other.GetFiles()) file.Delete();
                other.Delete();
            }
        }));
        test("A 1.2.5 upgrade never prefers a fresher backup over the healthy main file", () => WithTemp(folder =>
        {
            // 1.2.5 published the fresh main file first and copied the previous state to
            // .bak afterwards, so an upgrading disk can hold a newer-stamped backup of an
            // older lights-on state beside the healthy blackout main file.
            var store = new SettingsStore(folder);
            store.Save(new Preferences { Power = true, Output = OutputKind.Preview });
            File.Copy(store.FilePath, store.FilePath + ".bak");
            store.Save(new Preferences { Power = false, Output = OutputKind.Preview });
            File.SetLastWriteTimeUtc(store.FilePath, DateTime.UtcNow.AddHours(-2));
            File.SetLastWriteTimeUtc(store.FilePath + ".bak", DateTime.UtcNow.AddHours(-1));
            var reopened = new SettingsStore(folder);
            var loaded = reopened.Load();
            True(!loaded.Settings.Power);
            Equal(null, loaded.Notice);
            // The newer-stamped backup still holds the older lights-on state untouched.
            True(File.ReadAllText(store.FilePath + ".bak").Contains("\"power\": true"));
        }));
        test("A stale broken copy in another directory never raises the recovery notice", () => WithTemp(folder =>
        {
            var other = Directory.CreateTempSubdirectory("luma-test-");
            try
            {
                var primary = new SettingsStore(folder);
                primary.Save(new Preferences { Power = false });
                File.WriteAllText(Path.Combine(other.FullName, "settings.json"), "{bad");
                File.SetLastWriteTimeUtc(Path.Combine(other.FullName, "settings.json"),
                    DateTime.UtcNow.AddHours(-5));
                var reopened = new SettingsStore(folder, other.FullName);
                var loaded = reopened.Load();
                True(!loaded.Settings.Power);
                Equal(null, loaded.Notice);
                Equal(folder, reopened.Folder);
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

    private static IOException NotSupportedReplace()
    {
        // ERROR_NOT_SUPPORTED: what removable volumes report for ReplaceFile.
        var error = new IOException();
        error.HResult = unchecked((int)0x80070032);
        return error;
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

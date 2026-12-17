using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace Luma.Windows.Hardware;

internal sealed record ComponentPackage(string Name, string Version, int Size, string Hash, string Url);
internal sealed record ComponentFile(string Path, int Size, string Hash);
internal sealed record NativeList(ComponentPackage Driver, ComponentFile Library, ComponentFile[] Modules);
internal sealed record ComponentList(ComponentPackage Engine,
    Dictionary<string, ComponentFile> Files);

internal enum PackageState { Missing, Bundled, Downloaded, Damaged }

/// <summary>All executable names, sources and digests come from the embedded release manifest.
/// A user-selected file is only a source for verified import, never an executable path.
/// A normal startup does not touch the network.</summary>
internal sealed class ComponentStore(string appFolder, string dataFolder)
{
    private static readonly Lazy<ComponentList> Optional = new(() => Load<ComponentList>("Components"));
    private static readonly Lazy<NativeList> Required = new(() => Load<NativeList>("Native"));
    public static ComponentList List => Optional.Value;
    public static NativeList Native => Required.Value;
    public static ComponentPackage Engine => List.Engine;
    public static ComponentPackage Driver => Native.Driver;
    private readonly string _bundled = Path.GetFullPath(Path.Combine(appFolder, "Components"));
    private readonly string _root = Path.GetFullPath(Path.Combine(dataFolder, "Hardware"));
    private string Cache => Path.Combine(_root, "Packages");
    private string Runtime => Path.Combine(_root, "OpenRGB-" + Engine.Hash[..12]);

    private static T Load<T>(string name) where T : class
    {
        using var stream = typeof(ComponentStore).Assembly.GetManifestResourceStream($"Luma.Hardware.{name}.json")!;
        return JsonSerializer.Deserialize<T>(stream) ?? throw new InvalidDataException("缺少硬件清单。");
    }

    private static void Regular(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("硬件文件或目录是链接，已停止读取。");
    }

    private static void MakeFolder(string path)
    {
        Directory.CreateDirectory(path);
        Regular(path);
    }

    private static FileStream CheckedFile(string path, int size, string expected)
    {
        Regular(path);
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (stream.Length != size || !Convert.ToHexString(SHA256.HashData(stream)).Equals(expected, StringComparison.Ordinal))
                throw new InvalidDataException("组件校验失败，已阻止使用。请重新获取官方文件。");
            stream.Position = 0;
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    private FileStream Open(ComponentPackage component, out PackageState state)
    {
        bool damaged = false;
        foreach (var folder in new[] { _bundled, Cache })
        {
            string path = Path.Combine(folder, component.Name);
            if (!File.Exists(path)) continue;
            try
            {
                Regular(folder);
                if (folder == Cache) Regular(_root);
                var stream = CheckedFile(path, component.Size, component.Hash);
                state = folder == Cache ? PackageState.Downloaded : PackageState.Bundled;
                return stream;
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
            { damaged = true; }
        }
        if (damaged) throw new InvalidDataException("组件无法读取或校验未通过，已阻止使用。");
        throw new FileNotFoundException("缺少硬件组件，请在「硬件扩展」中按需获取。");
    }

    internal PackageState Inspect(ComponentPackage component)
    {
        try { using var locked = Open(component, out var state); return state; }
        catch (FileNotFoundException) { return PackageState.Missing; }
        catch (InvalidDataException) { return PackageState.Damaged; }
    }

    private string BeginTransfer(ComponentPackage package, CancellationToken token)
    {
        if (package != Engine && package != Driver) throw new InvalidDataException("未知组件。");
        token.ThrowIfCancellationRequested();
        MakeFolder(_root);
        MakeFolder(Cache);
        return Path.Combine(Cache, $"{Guid.NewGuid():N}.partial");
    }

    private void Commit(string temp, ComponentPackage package, CancellationToken token)
    {
        using (CheckedFile(temp, package.Size, package.Hash)) { }
        token.ThrowIfCancellationRequested();
        // Another view or installer may still have the same verified package open.
        // A sharing violation must never turn an already usable cache into an error.
        var target = Path.Combine(Cache, package.Name);
        if (File.Exists(target) && Inspect(package) == PackageState.Downloaded) return;
        File.Move(temp, target, true);
    }

    private static void Discard(string temp)
    {
        // Cleanup must not replace the actual failure (e.g. an interrupted download).
        try { File.Delete(temp); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    internal void Import(ComponentPackage package, string source, CancellationToken token)
    {
        if (package != Engine && package != Driver) throw new InvalidDataException("未知组件。");
        token.ThrowIfCancellationRequested();
        using var file = CheckedFile(source, package.Size, package.Hash);
        if (Inspect(package) is PackageState.Bundled or PackageState.Downloaded) return;
        string temp = BeginTransfer(package, token);
        try
        {
            // Let Windows copy file metadata as well. Only publish under the pinned name.
            File.Copy(file.Name, temp, false);
            Commit(temp, package, token);
        }
        finally { Discard(temp); }
    }

    internal async Task DownloadAsync(ComponentPackage package, IProgress<int>? progress,
        CancellationToken token, HttpMessageHandler? testHandler = null)
    {
        string temp = BeginTransfer(package, token);
        try
        {
            using var http = new HttpClient(testHandler ?? new HttpClientHandler { UseCookies = false });
            http.DefaultRequestHeaders.UserAgent.ParseAdd("LumaRGB/1.2");
            http.Timeout = Timeout.InfiniteTimeSpan;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromMinutes(4));
            using var reply = await ReceiveAsync(() => http.GetAsync(package.Url,
                HttpCompletionOption.ResponseHeadersRead, timeout.Token)).ConfigureAwait(false);
            reply.EnsureSuccessStatusCode();
            if (reply.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps ||
                (reply.Content.Headers.ContentLength is long length && length != package.Size))
                throw new InvalidDataException("官方文件长度或下载地址不匹配。");
            using (var input = await ReceiveAsync(() => reply.Content.ReadAsStreamAsync(timeout.Token)).ConfigureAwait(false))
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                var buffer = new byte[65536];
                int last = -1;
                int read;
                while ((read = await ReceiveAsync(() => input.ReadAsync(buffer, timeout.Token).AsTask()).ConfigureAwait(false)) > 0)
                {
                    if (output.Position + read > package.Size) throw new InvalidDataException("组件大小超出预期。");
                    await output.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
                    int percent = (int)(output.Position * 100 / package.Size);
                    if (percent != last) progress?.Report(last = percent);
                }
                if (output.Position != package.Size)
                    throw new HttpRequestException(HttpRequestError.ResponseEnded, "下载提前结束。");
            }
            Commit(temp, package, timeout.Token);
        }
        finally { Discard(temp); }
    }

    // With ResponseHeadersRead, the body can fail with HttpIOException after a 200.
    // Only exceptions from the response belong to the network, never file operations.
    private static async Task<T> ReceiveAsync<T>(Func<Task<T>> read)
    {
        try { return await read().ConfigureAwait(false); }
        catch (IOException e)
        {
            throw new HttpRequestException(HttpRequestError.ResponseEnded, "下载连接中断。", e);
        }
    }

    // Called only after the user requests a specific installer and confirms the second prompt.
    // Windows handles consent, publisher information and any UAC prompt. No unattended switches.
    internal async Task OpenInstallerAsync(ComponentPackage package, CancellationToken cancellation)
    {
        if (package != Driver) throw new InvalidDataException("未知组件。");
        using var file = Open(package, out _);
        cancellation.ThrowIfCancellationRequested();
        using var process = Process.Start(new ProcessStartInfo(file.Name)
            { UseShellExecute = true, WorkingDirectory = Environment.SystemDirectory });
        if (process != null) await process.WaitForExitAsync(cancellation).ConfigureAwait(false);
    }

    internal string Prepare(CancellationToken token)
    {
        using var file = Open(Engine, out _);
        MakeFolder(_root);
        if (!Directory.Exists(Runtime))
        {
            var staging = Path.Combine(_root, $"prepare-{Guid.NewGuid():N}");
            MakeFolder(staging);
            try
            {
                EngineArchive.Extract(file, staging, List.Files, token);
                using (LockRuntime(staging, token)) { }
                Directory.Move(staging, Runtime);
            }
            finally
            {
                // Remove only known files we just created. Never follow links or recursively delete a user folder.
                if (Directory.Exists(staging)) RemoveStaging(staging);
            }
        }
        using (LockRuntime(Runtime, token)) { }
        return Runtime;
    }

    private static void RemoveStaging(string staging)
    {
        try
        {
            Regular(staging);
            foreach (var item in List.Files.Values)
            {
                var path = Path.Combine(staging, item.Path);
                if (!File.Exists(path)) continue;
                Regular(Path.GetDirectoryName(path)!);
                Regular(path);
                File.Delete(path);
            }
            foreach (var name in new[] { "imageformats", "platforms", "styles" })
            {
                var path = Path.Combine(staging, name);
                if (!Directory.Exists(path)) continue;
                Regular(path);
                Directory.Delete(path, false);
            }
            Directory.Delete(staging, false);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) { }
    }

    private sealed class Locks : List<FileStream>, IDisposable
    {
        public void Dispose() { foreach (var stream in this) stream.Dispose(); }
    }

    internal static IDisposable LockRuntime(string folder, CancellationToken token)
    {
        var handles = new Locks();
        try
        {
            Regular(folder);
            var expected = List.Files.Values.ToDictionary(f => f.Path, StringComparer.Ordinal);
            var subfolders = new HashSet<string>(["imageformats", "platforms", "styles"], StringComparer.Ordinal);
            void CheckTree(string path)
            {
                foreach (string file in Directory.EnumerateFileSystemEntries(path))
                {
                    token.ThrowIfCancellationRequested();
                    Regular(file);
                    string name = Path.GetRelativePath(folder, file).Replace('\\', '/');
                    if (Directory.Exists(file) && subfolders.Remove(name))
                        CheckTree(file);
                    else if (expected.Remove(name, out var match))
                        handles.Add(CheckedFile(file, match.Size, match.Hash));
                    else throw new InvalidDataException("引擎目录含有未预期的文件，已阻止启动。");
                }
            }
            CheckTree(folder);
            if (expected.Count != 0) throw new InvalidDataException("引擎文件不完整，已阻止启动。");
            return handles;
        }
        catch { handles.Dispose(); throw; }
    }
}

using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Velopack;
using Velopack.Logging;
using Velopack.Sources;

namespace CampusNetAuth.App;

/// <summary>
/// 更新包镜像下载：线路测速 + 镜像下载（校验 GitHub 清单里的 SHA256/SHA1，失败回退直连）。
/// 镜像只改下载通道；版本清单仍由 GithubSource 提供，镜像无法让客户端装别的包。
/// </summary>
internal static class UpdateMirrorDownloader
{
    private const int ProbeBytes = 256 * 1024;
    private const int ProbeMinBytes = 64 * 1024;
    private const int ProbeTimeoutMs = 8000;
    private const int HeadTimeoutMs = 5000;
    private const long CacheTtlSeconds = 600;

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(6),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private static readonly object CacheLock = new();
    private static string _cacheVersion = "";
    private static long _cacheAt;
    private static JsonArray? _cacheMirrors;

    public static JsonObject Test(string? version, bool force)
    {
        if (!AppInfo.IsInstalled)
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = "仅安装版支持镜像下载",
                ["mirrors"] = new JsonArray(),
            };
        }
        var ver = (version ?? "").Trim();
        if (!UpdateMirrors.IsValidVersion(ver))
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = "缺少可测速的版本号",
                ["mirrors"] = new JsonArray(),
            };
        }

        lock (CacheLock)
        {
            if (!force && _cacheMirrors != null && _cacheVersion == ver
                && Utils.Now() - _cacheAt < CacheTtlSeconds)
            {
                return Result(ver, (JsonArray)_cacheMirrors.DeepClone());
            }
        }

        // 各线路并发探测：单条 8 秒超时，互不拖累
        var tasks = new Task<JsonObject>[UpdateMirrors.All.Count];
        for (var i = 0; i < UpdateMirrors.All.Count; i++)
            tasks[i] = ProbeAsync(UpdateMirrors.All[i], ver);
        Task.WaitAll(tasks);

        var arr = new JsonArray();
        foreach (var t in tasks) arr.Add(t.Result);
        lock (CacheLock)
        {
            _cacheVersion = ver;
            _cacheAt = Utils.Now();
            _cacheMirrors = (JsonArray)arr.DeepClone();
        }
        return Result(ver, arr);
    }

    private static JsonObject Result(string version, JsonArray mirrors)
    {
        var selected = UpdateMirrors.Find(Config.Load().GetString("update_mirror"));
        return new JsonObject
        {
            ["ok"] = true,
            ["version"] = version,
            ["file"] = UpdateMirrors.AssetFileName(version),
            ["selected"] = selected?.Id ?? UpdateMirrors.Direct.Id,
            ["mirrors"] = mirrors,
        };
    }

    private static async Task<JsonObject> ProbeAsync(UpdateMirror mirror, string version)
    {
        var url = UpdateMirrors.BuildAssetUrl(mirror, version, UpdateMirrors.AssetFileName(version));
        var clock = Stopwatch.StartNew();
        long got = 0;
        long latency = 0;
        double readSeconds = 0;
        string error = "";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Range = new RangeHeaderValue(0, ProbeBytes - 1);
            req.Headers.UserAgent.ParseAdd("CampusNetAuth/" + AppInfo.Version);
            using var cts = new CancellationTokenSource(ProbeTimeoutMs);
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!resp.IsSuccessStatusCode)
                throw new HttpRequestException("HTTP " + (int)resp.StatusCode);

            latency = clock.ElapsedMilliseconds;
            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token);
            var buf = new byte[32 * 1024];
            var readClock = Stopwatch.StartNew();
            try
            {
                while (got < ProbeBytes)
                {
                    var n = await stream.ReadAsync(buf, cts.Token);
                    if (n <= 0) break;
                    got += n;
                }
            }
            catch (OperationCanceledException)
            {
                // 读到部分数据被总时限截断：仍用已有样本估算（镜像冷缓存可能很慢）
            }
            readSeconds = readClock.Elapsed.TotalSeconds;
        }
        catch (Exception e)
        {
            error = Friendly(e);
        }

        if (got >= ProbeMinBytes && readSeconds > 0.05)
        {
            return new JsonObject
            {
                ["id"] = mirror.Id,
                ["name"] = mirror.Name,
                ["ok"] = true,
                ["speed"] = (long)(got / readSeconds),
                ["ms"] = latency,
                ["error"] = "",
            };
        }

        // 数据不足（常见于镜像冷缓存）：用 HEAD 判断线路是否可达，标为"可用但未测出速度"
        var (reachable, headMs, headError) = await HeadAsync(url);
        if (reachable)
        {
            return new JsonObject
            {
                ["id"] = mirror.Id,
                ["name"] = mirror.Name,
                ["ok"] = true,
                ["speed"] = 0,
                ["ms"] = headMs,
                ["error"] = "",
            };
        }
        return new JsonObject
        {
            ["id"] = mirror.Id,
            ["name"] = mirror.Name,
            ["ok"] = false,
            ["speed"] = 0,
            ["ms"] = 0,
            ["error"] = error.Length > 0 ? error : headError,
        };
    }

    private static async Task<(bool Ok, long Ms, string Error)> HeadAsync(string url)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Head, url);
            req.Headers.UserAgent.ParseAdd("CampusNetAuth/" + AppInfo.Version);
            using var cts = new CancellationTokenSource(HeadTimeoutMs);
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!resp.IsSuccessStatusCode)
                return (false, 0, "HTTP " + (int)resp.StatusCode);
            return (true, clock.ElapsedMilliseconds, "");
        }
        catch (Exception e)
        {
            return (false, 0, Friendly(e));
        }
    }

    private static string Friendly(Exception e) => e switch
    {
        OperationCanceledException => "超时",
        HttpRequestException h => string.IsNullOrWhiteSpace(h.Message) ? "连接失败" : Utils.Truncate(h.Message, 80),
        _ => Utils.Truncate(e.Message, 80),
    };

    /// <summary>按镜像下载一个资产到 localFile；校验不通过时抛异常，由调用方回退直连。</summary>
    public static async Task DownloadAsync(UpdateMirror mirror, VelopackAsset asset,
        string localFile, Action<int> progress, CancellationToken token)
    {
        var version = asset.Version.ToString();
        if (!UpdateMirrors.IsValidVersion(version))
            throw new InvalidOperationException("更新包版本号异常");
        var url = UpdateMirrors.BuildAssetUrl(mirror, version, asset.FileName);
        var tmp = localFile + ".part";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(localFile) ?? ".");
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd("CampusNetAuth/" + AppInfo.Version);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
            // 完整包在慢速镜像上可能要十几分钟：不放宽总时限，只依赖取消与读流超时
            cts.CancelAfter(TimeSpan.FromMinutes(30));
            using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!resp.IsSuccessStatusCode)
                throw new HttpRequestException("HTTP " + (int)resp.StatusCode);

            var total = resp.Content.Headers.ContentLength is long len && len > 0 ? len : asset.Size;
            await using (var src = await resp.Content.ReadAsStreamAsync(cts.Token))
            await using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buf = new byte[64 * 1024];
                long done = 0;
                var lastPct = -1;
                int n;
                while ((n = await src.ReadAsync(buf, cts.Token)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n), cts.Token);
                    done += n;
                    var pct = (int)Math.Clamp(done * 100 / Math.Max(1, total), 0, 100);
                    if (pct == lastPct) continue;
                    lastPct = pct;
                    progress(pct);
                }
            }

            VerifyChecksum(tmp, asset);
            File.Move(tmp, localFile, overwrite: true);
            progress(100);
            Log.Info("镜像 {0} 下载完成：{1}（{2:N1} MB）",
                mirror.Name, asset.FileName, asset.Size / 1048576.0);
        }
        catch
        {
            TryDelete(tmp);
            throw;
        }
    }

    private static void VerifyChecksum(string path, VelopackAsset asset)
    {
        var sha256 = NormalizeHash(asset.SHA256);
        if (sha256.Length > 0)
        {
            using var fs = File.OpenRead(path);
            var actual = Convert.ToHexString(SHA256.HashData(fs));
            if (!actual.Equals(sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("SHA256 校验不匹配");
            return;
        }
        var sha1 = NormalizeHash(asset.SHA1);
        if (sha1.Length > 0)
        {
            using var fs = File.OpenRead(path);
            var actual = Convert.ToHexString(SHA1.HashData(fs));
            if (!actual.Equals(sha1, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("SHA1 校验不匹配");
        }
    }

    private static string NormalizeHash(string? hash) =>
        (hash ?? "").Trim().Replace("-", "");

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 临时文件清理失败不影响错误的向上传递
        }
    }
}

/// <summary>把 GithubSource 的清单与镜像下载拼在一起；镜像失败时静默回退直连。</summary>
internal sealed class MirrorUpdateSource : IUpdateSource
{
    private readonly GithubSource _github;
    private readonly UpdateMirror _mirror;

    public MirrorUpdateSource(GithubSource github, UpdateMirror mirror)
    {
        _github = github;
        _mirror = mirror;
    }

    public Task<VelopackAssetFeed> GetReleaseFeed(IVelopackLogger logger, string? appId,
        string channel, Guid? stagingId = null, VelopackAsset? latestLocalRelease = null) =>
        _github.GetReleaseFeed(logger, appId, channel, stagingId, latestLocalRelease);

    public async Task DownloadReleaseEntry(IVelopackLogger logger, VelopackAsset releaseEntry,
        string localFile, Action<int> progress, CancellationToken cancelToken)
    {
        try
        {
            await UpdateMirrorDownloader.DownloadAsync(_mirror, releaseEntry, localFile, progress, cancelToken);
        }
        catch (OperationCanceledException) when (cancelToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            Log.Warn("镜像 {0} 下载 {1} 失败，回退 GitHub 直连：{2}",
                _mirror.Name, releaseEntry.FileName, e.Message);
            await _github.DownloadReleaseEntry(logger, releaseEntry, localFile, progress, cancelToken);
        }
    }
}

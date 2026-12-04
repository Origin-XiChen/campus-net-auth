using System.Text.RegularExpressions;

namespace CampusNetAuth;

/// <summary>更新包下载线路：GitHub 直连（空前缀）或第三方加速镜像。</summary>
public sealed record UpdateMirror(string Id, string Name, string Prefix);

public static class UpdateMirrors
{
    public static readonly UpdateMirror Direct = new("github", "GitHub 直连", "");

    public static readonly IReadOnlyList<UpdateMirror> All = new[]
    {
        Direct,
        new UpdateMirror("ghfast", "ghfast.top", "https://ghfast.top/"),
        new UpdateMirror("gh-proxy", "gh-proxy.com", "https://gh-proxy.com/"),
        new UpdateMirror("ghproxy-net", "ghproxy.net", "https://ghproxy.net/"),
        new UpdateMirror("moeyy", "github.moeyy.xyz", "https://github.moeyy.xyz/"),
        new UpdateMirror("llkk", "gh.llkk.cc", "https://gh.llkk.cc/"),
    };

    /// <summary>空值回落到直连；未知 id 返回 null（调用方按直连处理）。</summary>
    public static UpdateMirror? Find(string? id)
    {
        var key = (id ?? "").Trim().ToLowerInvariant();
        if (key.Length == 0) return Direct;
        foreach (var m in All)
        {
            if (m.Id == key) return m;
        }
        return null;
    }

    public static bool IsValidVersion(string? version) =>
        !string.IsNullOrEmpty(version)
        && Regex.IsMatch(version, "^[0-9A-Za-z.\\-]{1,32}$");

    public static string AssetFileName(string version) =>
        AppInfo.AppName + "-" + version + "-full.nupkg";

    /// <summary>
    /// 镜像地址 = 加速前缀 + GitHub Release 资产原始地址。发布 tag 一律是 V 前缀
    /// （如 V1.0.4）；只在版本号通过白名单校验后调用，避免把任意串拼进 URL。
    /// </summary>
    public static string BuildAssetUrl(UpdateMirror mirror, string version, string fileName) =>
        mirror.Prefix + "https://github.com/" + AppInfo.GitHubRepo +
        "/releases/download/V" + version + "/" + fileName;
}

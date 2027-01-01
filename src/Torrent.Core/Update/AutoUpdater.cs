using System.Net.Http.Headers;
using System.Text.Json;
using Torrent.Core.Audit;
using Torrent.Core.Network;

namespace Torrent.Core.Update;

/// <summary>
/// GitHub Releases から取得した最新バージョン情報。
/// </summary>
public sealed record UpdateInfo(
    Version CurrentVersion,
    Version LatestVersion,
    string TagName,
    string ReleaseTitle,
    string ReleaseNotes,
    string ReleasePageUrl,
    string? InstallerDownloadUrl,
    long InstallerSizeBytes)
{
    /// <summary>現在のバージョンより新しいリリースが存在するか。</summary>
    public bool HasUpdate => LatestVersion > CurrentVersion;
}

/// <summary>
/// 公式 GitHub Releases API のみを参照する透明性の高い自動アップデータ。
/// すべての通信は NetworkGuard（NIC固定・VPN Kill-Switch）を経由し、AuditLog に記録される。
/// </summary>
public sealed class AutoUpdater
{
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/pfutoz/torrent/releases/latest";

    private readonly NetworkGuard _networkGuard;
    private readonly AuditLog _audit;

    public AutoUpdater(NetworkGuard networkGuard, AuditLog audit)
    {
        _networkGuard = networkGuard;
        _audit = audit;
    }

    /// <summary>
    /// GitHub Releases API から最新リリース情報を取得して現在バージョンと比較する。
    /// </summary>
    public async Task<UpdateInfo?> CheckForUpdateAsync(Version currentVersion, CancellationToken ct = default)
    {
        _networkGuard.EnsureTrafficAllowed();
        _audit.Info(AuditCategory.Network, $"アップデート確認を開始: {LatestReleaseApiUrl}");

        using var http = _networkGuard.CreateBoundHttpClient(TimeSpan.FromSeconds(12));
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Torrent", currentVersion.ToString(3)));
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        using var resp = await http.GetAsync(LatestReleaseApiUrl, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            _audit.Warn(AuditCategory.Network, $"アップデート確認失敗: HTTP {(int)resp.StatusCode}");
            return null;
        }

        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var tagName = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? string.Empty : string.Empty;
        if (!TryParseVersionTag(tagName, out var latestVer))
            return null;

        var title = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? tagName : tagName;
        var notes = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? string.Empty : string.Empty;
        var pageUrl = root.TryGetProperty("html_url", out var urlEl) ? urlEl.GetString() ?? "https://github.com/pfutoz/torrent/releases" : "https://github.com/pfutoz/torrent/releases";

        string? installerUrl = null;
        long installerSize = 0;

        if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsEl.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var an) ? an.GetString() ?? string.Empty : string.Empty;
                if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                    name.Contains("TorrentSetup", StringComparison.OrdinalIgnoreCase))
                {
                    var dl = asset.TryGetProperty("browser_download_url", out var dlEl) ? dlEl.GetString() : null;
                    if (!string.IsNullOrWhiteSpace(dl) && IsTrustedGitHubUrl(dl))
                    {
                        installerUrl = dl;
                        installerSize = asset.TryGetProperty("size", out var szEl) ? szEl.GetInt64() : 0;
                        break;
                    }
                }
            }
        }

        var info = new UpdateInfo(currentVersion, latestVer, tagName, title, notes, pageUrl, installerUrl, installerSize);
        _audit.Info(AuditCategory.Engine, info.HasUpdate
            ? $"新バージョンを検出: {currentVersion} -> {latestVer} ({tagName})"
            : $"Torrent は最新バージョンです ({currentVersion})");
        return info;
    }

    /// <summary>
    /// 公式 GitHub リリースから TorrentSetup.exe を一時フォルダへダウンロードする。
    /// </summary>
    public async Task<string> DownloadInstallerAsync(UpdateInfo info, IProgress<double>? progress, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(info.InstallerDownloadUrl) || !IsTrustedGitHubUrl(info.InstallerDownloadUrl))
            throw new InvalidOperationException("信頼できる公式 GitHub リリース URL が見つかりません。");

        _networkGuard.EnsureTrafficAllowed();

        var tempDir = Path.Combine(Path.GetTempPath(), "TorrentUpdate");
        Directory.CreateDirectory(tempDir);
        var destPath = Path.Combine(tempDir, $"TorrentSetup_{info.LatestVersion}.exe");

        using var http = _networkGuard.CreateBoundHttpClient(TimeSpan.FromMinutes(3));
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Torrent", info.CurrentVersion.ToString(3)));

        using var resp = await http.GetAsync(info.InstallerDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        // リダイレクト先も公式 GitHub ドメイン配下であることを確認
        var finalUri = resp.RequestMessage?.RequestUri?.AbsoluteUri;
        if (!string.IsNullOrWhiteSpace(finalUri) && !IsTrustedGitHubUrl(finalUri))
            throw new InvalidOperationException($"予期しないダウンロード先ドメインをブロックしました: {finalUri}");

        long total = resp.Content.Headers.ContentLength ?? info.InstallerSizeBytes;
        await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

        var buffer = new byte[81920];
        long downloaded = 0;
        while (true)
        {
            int n = await src.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (n == 0) break;
            await dst.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            downloaded += n;
            if (total > 0)
                progress?.Report(Math.Clamp((downloaded * 100.0) / total, 0, 100));
        }

        _audit.Info(AuditCategory.Engine, $"アップデートインストーラをダウンロードしました: {destPath}");
        return destPath;
    }

    /// <summary>タグ文字列（例: "v1.2.0"）を Version 型へ安全にパースする。</summary>
    public static bool TryParseVersionTag(string? tag, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(tag)) return false;
        var clean = tag.Trim().TrimStart('v', 'V');
        int dash = clean.IndexOf('-');
        if (dash > 0) clean = clean[..dash];
        return Version.TryParse(clean, out version!);
    }

    /// <summary>URL が公式 GitHub ダウンロードドメイン（HTTPS）であるかを厳格に検証する。</summary>
    public static bool IsTrustedGitHubUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            return false;

        var host = uri.Host.ToLowerInvariant();
        return host == "github.com"
               || host == "objects.githubusercontent.com"
               || host == "release-assets.githubusercontent.com"
               || host.EndsWith(".githubusercontent.com", StringComparison.Ordinal);
    }
}

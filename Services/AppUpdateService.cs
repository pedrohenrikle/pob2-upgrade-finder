using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using PoB2UpgradeFinder.Models;

namespace PoB2UpgradeFinder.Services;

public sealed partial class AppUpdateService
{
    public const string CurrentVersion = "2026.12.30-r1";

    private readonly AppConfigService _config;
    private readonly HttpClient _http;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _repo;
    private UpdateCheckResponse? _cached;
    private DateTimeOffset _cachedAt = DateTimeOffset.MinValue;

    [GeneratedRegex(@"\d+")]
    private static partial Regex NumberRegex();

    public AppUpdateService(
        IConfiguration configuration,
        AppConfigService config,
        IHttpClientFactory httpFactory,
        IHostApplicationLifetime lifetime)
    {
        _config = config;
        _http = httpFactory.CreateClient("PoE");
        _lifetime = lifetime;
        _repo = (configuration.GetValue("AppSettings:UpdateRepo", "pedrohenrikle/pob2-upgrade-finder") ?? "").Trim().Trim('/');
    }

    public bool CanSelfUpdate()
    {
        var exe = Environment.ProcessPath;
        return !string.IsNullOrEmpty(exe)
            && string.Equals(Path.GetFileName(exe), "PoB2UpgradeFinder.exe", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<UpdateCheckResponse> CheckForUpdateAsync(bool force, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!force && _cached != null && (DateTimeOffset.UtcNow - _cachedAt).TotalMinutes < 10)
                return _cached;

            var canSelf = CanSelfUpdate();
            if (string.IsNullOrWhiteSpace(_repo) || !_repo.Contains('/'))
            {
                return new UpdateCheckResponse
                {
                    CurrentVersion = CurrentVersion,
                    CanSelfUpdate = canSelf,
                    Repo = _repo,
                    Error = "RepositÃ³rio de atualizaÃ§Ã£o nÃ£o configurado."
                };
            }

            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{_repo}/releases/latest");
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
                using var resp = await _http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    var errRes = new UpdateCheckResponse
                    {
                        CurrentVersion = CurrentVersion,
                        LatestVersion = CurrentVersion,
                        UpdateAvailable = false,
                        CanSelfUpdate = canSelf,
                        Repo = _repo,
                        ReleaseUrl = $"https://github.com/{_repo}/releases",
                        Error = resp.StatusCode == System.Net.HttpStatusCode.NotFound
                            ? "Nenhuma release publicada ainda."
                            : $"GitHub respondeu HTTP {(int)resp.StatusCode}."
                    };
                    _cached = errRes;
                    _cachedAt = DateTimeOffset.UtcNow;
                    return errRes;
                }

                var json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;

                var rawTag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "" : "";
                var latestVer = rawTag.TrimStart('v', 'V').Trim();
                var releaseUrl = root.TryGetProperty("html_url", out var urlEl) ? urlEl.GetString() ?? "" : $"https://github.com/{_repo}/releases";
                var body = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? "" : "";
                DateTimeOffset? publishedAt = null;
                if (root.TryGetProperty("published_at", out var pubEl) && pubEl.ValueKind == JsonValueKind.String
                    && DateTimeOffset.TryParse(pubEl.GetString(), out var dt))
                {
                    publishedAt = dt;
                }

                var downloadUrl = "";
                long assetSize = 0;
                if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                {
                    foreach (var a in assets.EnumerateArray())
                    {
                        var name = a.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                        var dl = a.TryGetProperty("browser_download_url", out var dlEl) ? dlEl.GetString() ?? "" : "";
                        var sz = a.TryGetProperty("size", out var szEl) && szEl.ValueKind == JsonValueKind.Number ? szEl.GetInt64() : 0;
                        if (string.Equals(name, "PoB2UpgradeFinder.zip", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(dl))
                        {
                            downloadUrl = dl;
                            assetSize = sz;
                            break;
                        }
                        if (string.IsNullOrEmpty(downloadUrl) && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(dl))
                        {
                            downloadUrl = dl;
                            assetSize = sz;
                        }
                    }
                }

                var res = new UpdateCheckResponse
                {
                    CurrentVersion = CurrentVersion,
                    LatestVersion = latestVer,
                    UpdateAvailable = !string.IsNullOrEmpty(latestVer) && !string.IsNullOrEmpty(downloadUrl) && IsNewerVersion(latestVer, CurrentVersion),
                    CanSelfUpdate = canSelf,
                    Repo = _repo,
                    ReleaseUrl = releaseUrl,
                    DownloadUrl = downloadUrl,
                    ReleaseNotes = body.Trim(),
                    AssetSize = assetSize,
                    PublishedAt = publishedAt
                };

                _cached = res;
                _cachedAt = DateTimeOffset.UtcNow;
                return res;
            }
            catch (Exception ex)
            {
                return new UpdateCheckResponse
                {
                    CurrentVersion = CurrentVersion,
                    LatestVersion = CurrentVersion,
                    UpdateAvailable = false,
                    CanSelfUpdate = canSelf,
                    Repo = _repo,
                    ReleaseUrl = $"https://github.com/{_repo}/releases",
                    Error = ex.Message
                };
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string> ApplyUpdateAsync(CancellationToken ct)
    {
        var check = await CheckForUpdateAsync(force: true, ct);
        if (!check.UpdateAvailable || string.IsNullOrWhiteSpace(check.DownloadUrl))
            throw new InvalidOperationException(check.Error ?? "Nenhuma atualizaÃ§Ã£o disponÃ­vel.");

        if (!CanSelfUpdate())
            throw new InvalidOperationException("AtualizaÃ§Ã£o automÃ¡tica disponÃ­vel apenas no executÃ¡vel portÃ¡til (PoB2UpgradeFinder.exe).");

        if (!Uri.TryCreate(check.DownloadUrl, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
            || (!uri.Host.EndsWith("github.com", StringComparison.OrdinalIgnoreCase)
                && !uri.Host.EndsWith("githubusercontent.com", StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("URL de download invÃ¡lida.");
        }

        var exePath = Environment.ProcessPath!;
        var installDir = Path.GetDirectoryName(exePath)
            ?? throw new InvalidOperationException("NÃ£o foi possÃ­vel identificar a pasta de instalaÃ§Ã£o.");

        var workDir = Path.Combine(_config.TempDir, $"update_{Guid.NewGuid():N}");
        var zipPath = Path.Combine(workDir, "update.zip");
        var extractedDir = Path.Combine(workDir, "extracted");
        Directory.CreateDirectory(workDir);

        try
        {
            using (var resp = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                await using var fs = File.Create(zipPath);
                await resp.Content.CopyToAsync(fs, ct);
            }

            ZipFile.ExtractToDirectory(zipPath, extractedDir, overwriteFiles: true);

            // Handle zips that wrap files in a single top-level directory
            var payloadDir = extractedDir;
            if (!File.Exists(Path.Combine(payloadDir, "PoB2UpgradeFinder.exe")))
            {
                var subDirs = Directory.GetDirectories(extractedDir);
                if (subDirs.Length == 1 && File.Exists(Path.Combine(subDirs[0], "PoB2UpgradeFinder.exe")))
                    payloadDir = subDirs[0];
            }

            if (!File.Exists(Path.Combine(payloadDir, "PoB2UpgradeFinder.exe"))
                || !File.Exists(Path.Combine(payloadDir, "wwwroot", "index.html"))
                || !File.Exists(Path.Combine(payloadDir, "lua", "eval_engine.lua")))
            {
                throw new InvalidOperationException("O pacote baixado parece incompleto. AtualizaÃ§Ã£o abortada.");
            }

            var scriptPath = Path.Combine(workDir, "apply_update.ps1");
            var safePayload = EscapePsSingle(payloadDir);
            var safeInstall = EscapePsSingle(installDir);
            var safeExe = EscapePsSingle(exePath);
            var safeWork = EscapePsSingle(workDir);
            var curPid = Environment.ProcessId;

            var script = $$"""
                $ErrorActionPreference = 'SilentlyContinue'
                $targetPid = {{curPid}}
                $payload = '{{safePayload}}'
                $install = '{{safeInstall}}'
                $exe = '{{safeExe}}'
                $work = '{{safeWork}}'

                Wait-Process -Id $targetPid -Timeout 10 -ErrorAction SilentlyContinue
                $still = Get-Process -Id $targetPid -ErrorAction SilentlyContinue
                if ($still) {
                  Stop-Process -Id $targetPid -Force -ErrorAction SilentlyContinue
                  Start-Sleep -Milliseconds 500
                }

                for ($attempt = 0; $attempt -lt 6; $attempt++) {
                  try {
                    Copy-Item -Path (Join-Path $payload '*') -Destination $install -Recurse -Force -ErrorAction Stop
                    break
                  } catch {
                    Start-Sleep -Milliseconds 500
                  }
                }

                Start-Process -FilePath $exe -WorkingDirectory $install | Out-Null
                Start-Sleep -Milliseconds 1200
                Remove-Item -Path $work -Recurse -Force -ErrorAction SilentlyContinue
                """;

            await File.WriteAllTextAsync(scriptPath, script, new UTF8Encoding(false), ct);

            var psi = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-WindowStyle");
            psi.ArgumentList.Add("Hidden");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(scriptPath);
            Process.Start(psi);

            _ = Task.Run(async () =>
            {
                await Task.Delay(400);
                _lifetime.StopApplication();
            });

            return check.LatestVersion;
        }
        catch
        {
            try { Directory.Delete(workDir, recursive: true); } catch { }
            throw;
        }
    }

    public static bool IsNewerVersion(string latest, string current)
    {
        var l = ParseVersionParts(latest);
        var c = ParseVersionParts(current);
        var len = Math.Max(l.Count, c.Count);
        for (var i = 0; i < len; i++)
        {
            var lv = i < l.Count ? l[i] : 0;
            var cv = i < c.Count ? c[i] : 0;
            if (lv != cv) return lv > cv;
        }
        return false;
    }

    private static List<int> ParseVersionParts(string version)
    {
        var list = new List<int>();
        foreach (Match m in NumberRegex().Matches(version ?? ""))
        {
            if (int.TryParse(m.Value, out var n))
                list.Add(n);
        }
        return list;
    }

    private static string EscapePsSingle(string value) => value.Replace("'", "''");
}

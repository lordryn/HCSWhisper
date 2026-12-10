using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace HCSWhisper
{
    public sealed class ReleaseUpdateInfo
    {
        public string LatestVersion { get; init; }
        public string TagName { get; init; }
        public string ReleaseNotes { get; init; }
        public string ZipDownloadUrl { get; init; }
        public string ExpectedSha256Hex { get; init; }
        public string HtmlUrl { get; init; }
    }

    /// <summary>
    /// Checks GitHub Releases (API v2022-11-28) for newer HCSWhisper builds, enforces strict
    /// GitHub/GitHubUserContent HTTPS origin checks, verifies SHA-256 package digests before extraction,
    /// stages inside a private %LOCALAPPDATA%\HCSWhisper\updates\&lt;guid&gt; directory, and performs
    /// Zip-Slip-safe entry-by-entry extraction.
    /// </summary>
    public static class AutoUpdater
    {
        private static readonly HttpClient Http = CreateHttpClient();

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd($"HCSWhisper/{HcsVersion.Current}");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
            return client;
        }

        public static bool IsAllowedReleaseOrigin(Uri uri)
        {
            if (uri == null || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                return false;

            string expectedPrefix = $"/{HcsVersion.GitHubOwner}/{HcsVersion.GitHubRepo}/";
            if (string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
            {
                return uri.AbsolutePath.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase);
            }

            if (string.Equals(uri.Host, "objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(uri.Host, "release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            return false;
        }

        public static bool IsAllowedReleaseOrigin(string rawUrl) =>
            Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) && IsAllowedReleaseOrigin(uri);

        public static bool TryParseSha256Digest(string raw, out string normalizedHex)
        {
            normalizedHex = null;
            if (string.IsNullOrWhiteSpace(raw))
                return false;

            string trimmed = raw.Trim();
            if (trimmed.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed.Substring("sha256:".Length).Trim();

            // Support "<64-hex>  HCSWhisper-win-x64.zip" sidecar format as well
            int wsIdx = trimmed.IndexOfAny(new[] { ' ', '\t', '\r', '\n' });
            if (wsIdx > 0)
                trimmed = trimmed.Substring(0, wsIdx);

            if (trimmed.Length != 64)
                return false;

            for (int i = 0; i < 64; i++)
            {
                char c = trimmed[i];
                bool isHex = (c >= '0' && c <= '9') ||
                             (c >= 'a' && c <= 'f') ||
                             (c >= 'A' && c <= 'F');
                if (!isHex)
                    return false;
            }

            normalizedHex = trimmed.ToLowerInvariant();
            return true;
        }

        public static void ValidateAndExtractZipSafely(string zipPath, string destinationDir)
        {
            string rootFull = Path.GetFullPath(destinationDir)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;

            using var archive = ZipFile.OpenRead(zipPath);

            // Pass 1: Pre-validate all entries for Zip-Slip traversal before writing any file
            foreach (var entry in archive.Entries)
            {
                string destPath = Path.GetFullPath(Path.Combine(rootFull, entry.FullName));
                if (!destPath.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException($"Aborted update: blocked Zip-Slip path traversal entry '{entry.FullName}'.");
                }
            }

            // Pass 2: Extract entries cleanly
            foreach (var entry in archive.Entries)
            {
                string destPath = Path.GetFullPath(Path.Combine(rootFull, entry.FullName));
                if (string.IsNullOrEmpty(entry.Name))
                {
                    Directory.CreateDirectory(destPath);
                    continue;
                }

                string parent = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);

                entry.ExtractToFile(destPath, overwrite: true);
            }
        }

        public static async Task<ReleaseUpdateInfo> CheckLatestReleaseAsync(CancellationToken ct = default)
        {
            string url = $"https://api.github.com/repos/{HcsVersion.GitHubOwner}/{HcsVersion.GitHubRepo}/releases/latest";
            using var resp = await Http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string tag = root.TryGetProperty("tag_name", out var tProp) ? (tProp.GetString() ?? "") : "";
            string cleanVer = tag.TrimStart('v', 'V').Trim();
            if (!Version.TryParse(cleanVer, out Version latest) ||
                !Version.TryParse(HcsVersion.Current, out Version current) ||
                latest <= current)
            {
                return null;
            }

            string body = root.TryGetProperty("body", out var bProp) ? (bProp.GetString() ?? "") : "";
            string htmlUrl = root.TryGetProperty("html_url", out var hProp) ? (hProp.GetString() ?? "") : "";
            string zipUrl = null;
            string zipName = null;
            string expectedSha256 = null;
            string sha256AssetUrl = null;

            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out var nProp) ? (nProp.GetString() ?? "") : "";
                    string dlUrl = asset.TryGetProperty("browser_download_url", out var dProp) ? dProp.GetString() : null;

                    if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && zipUrl == null)
                    {
                        zipName = name;
                        zipUrl = dlUrl;
                        if (asset.TryGetProperty("digest", out var digProp) &&
                            digProp.ValueKind == JsonValueKind.String &&
                            TryParseSha256Digest(digProp.GetString(), out var parsedDigest))
                        {
                            expectedSha256 = parsedDigest;
                        }
                    }
                    else if (name.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase) && sha256AssetUrl == null)
                    {
                        sha256AssetUrl = dlUrl;
                    }
                }
            }

            if (string.IsNullOrEmpty(zipUrl) || !IsAllowedReleaseOrigin(zipUrl))
                return null;

            // Fallback to accompanying .sha256 release asset if API digest field is absent
            if (string.IsNullOrEmpty(expectedSha256) && !string.IsNullOrEmpty(sha256AssetUrl) && IsAllowedReleaseOrigin(sha256AssetUrl))
            {
                using var shaResp = await Http.GetAsync(sha256AssetUrl, ct).ConfigureAwait(false);
                if (shaResp.IsSuccessStatusCode &&
                    IsAllowedReleaseOrigin(shaResp.RequestMessage?.RequestUri))
                {
                    string shaText = await shaResp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    if (TryParseSha256Digest(shaText, out var parsedFromAsset))
                    {
                        expectedSha256 = parsedFromAsset;
                    }
                }
            }

            if (string.IsNullOrEmpty(expectedSha256))
                return null;

            return new ReleaseUpdateInfo
            {
                LatestVersion = cleanVer,
                TagName = tag,
                ReleaseNotes = body,
                ZipDownloadUrl = zipUrl,
                ExpectedSha256Hex = expectedSha256,
                HtmlUrl = htmlUrl
            };
        }

        public static void ShowUpdatePromptOnUiThread(
            Form owner,
            ReleaseUpdateInfo info,
            HcsConfig config,
            string pluginDir,
            Action requestVoiceAttackClose,
            Action<string, string> log)
        {
            if (owner == null || owner.IsDisposed)
                return;

            if (owner.InvokeRequired)
            {
                owner.BeginInvoke(new Action(() =>
                    ShowUpdatePromptOnUiThread(owner, info, config, pluginDir, requestVoiceAttackClose, log)));
                return;
            }

            using var dlg = new UpdatePromptDialog(info, config, pluginDir, requestVoiceAttackClose, log);
            dlg.ShowDialog(owner.Visible ? owner : null);
        }

        internal static async Task DownloadAndLaunchUpdaterAsync(
            ReleaseUpdateInfo info,
            string pluginDir,
            Action<string> onProgress,
            Action requestVoiceAttackClose)
        {
            if (info == null || !IsAllowedReleaseOrigin(info.ZipDownloadUrl))
                throw new InvalidOperationException("Refusing update download from untrusted origin.");

            if (!TryParseSha256Digest(info.ExpectedSha256Hex, out string expectedShaHex))
                throw new InvalidOperationException("Refusing update download without a verified SHA-256 digest.");

            string updatesRoot = Path.Combine(HcsConfig.DataDir, "updates");
            string privateStageDir = Path.Combine(updatesRoot, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(privateStageDir);

            string stagedZip = Path.Combine(privateStageDir, $"HCSWhisper-update-{info.LatestVersion}.zip");
            string updaterScript = Path.Combine(privateStageDir, "apply_update.ps1");

            try
            {
                onProgress?.Invoke($"Downloading HCSWhisper v{info.LatestVersion}...");

                using (var resp = await Http.GetAsync(info.ZipDownloadUrl, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
                {
                    resp.EnsureSuccessStatusCode();

                    if (!IsAllowedReleaseOrigin(resp.RequestMessage?.RequestUri))
                    {
                        throw new InvalidOperationException("Refusing redirected update download from untrusted origin.");
                    }

                    long? totalBytes = resp.Content.Headers.ContentLength;
                    using var netStream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
                    using var fs = new FileStream(stagedZip, FileMode.Create, FileAccess.Write, FileShare.None);

                    byte[] buf = new byte[65536];
                    long readTotal = 0;
                    int read;
                    while ((read = await netStream.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
                    {
                        await fs.WriteAsync(buf, 0, read).ConfigureAwait(false);
                        readTotal += read;
                        if (totalBytes.HasValue && totalBytes.Value > 0)
                        {
                            int pct = (int)(readTotal * 100L / totalBytes.Value);
                            onProgress?.Invoke($"Downloading HCSWhisper v{info.LatestVersion}... {pct}%");
                        }
                    }
                }

                onProgress?.Invoke("Verifying SHA-256 package signature & Zip-Slip safety...");

                byte[] actualHash;
                using (var verifyFs = new FileStream(stagedZip, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    actualHash = SHA256.HashData(verifyFs);
                }

                byte[] expectedHash = Convert.FromHexString(expectedShaHex);
                if (!CryptographicOperations.FixedTimeEquals(actualHash, expectedHash))
                {
                    throw new InvalidDataException(
                        $"SHA-256 digest mismatch! Expected {expectedShaHex.Substring(0, 12)}.., got {Convert.ToHexString(actualHash).ToLowerInvariant().Substring(0, 12)}..");
                }

                // Pre-validate every archive entry in C# before spawning updater script
                using (var archive = ZipFile.OpenRead(stagedZip))
                {
                    string probeRoot = Path.GetFullPath(Path.Combine(privateStageDir, "probe")) + Path.DirectorySeparatorChar;
                    foreach (var entry in archive.Entries)
                    {
                        string resolved = Path.GetFullPath(Path.Combine(probeRoot, entry.FullName));
                        if (!resolved.StartsWith(probeRoot, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new InvalidDataException($"Blocked Zip-Slip entry in update archive: '{entry.FullName}'.");
                        }
                    }
                }

                onProgress?.Invoke("Staging update and requesting graceful VoiceAttack 2 restart...");

                string appsDir = Path.GetDirectoryName(pluginDir) ?? Path.Combine(AppContext.BaseDirectory, "Apps");
                string vaRoot = Path.GetDirectoryName(appsDir) ?? AppContext.BaseDirectory;
                string vaExe = Path.Combine(vaRoot, "VoiceAttack.exe");
                bool isSteam = File.Exists(Path.Combine(vaRoot, "steam_api64.dll")) ||
                               vaRoot.Contains("steamapps", StringComparison.OrdinalIgnoreCase);

                int currentPid = Process.GetCurrentProcess().Id;
                string engineStamp = Path.Combine(HcsConfig.EngineDir, ".bundle-version");

                string psContent = $@"
$ErrorActionPreference = 'Stop'
$vaPid = {currentPid}
for ($i = 0; $i -lt 480; $i++) {{
    if (-not (Get-Process -Id $vaPid -ErrorAction SilentlyContinue)) {{ break }}
    Start-Sleep -Milliseconds 250
}}
if (Get-Process -Id $vaPid -ErrorAction SilentlyContinue) {{
    exit 1
}}
Start-Sleep -Milliseconds 400

$zipPath = '{stagedZip.Replace("'", "''")}'
$expectedSha = '{expectedShaHex}'
$actualSha = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actualSha -ne $expectedSha) {{
    throw 'SHA-256 verification failed during staged update.'
}}

$appsDir = [System.IO.Path]::GetFullPath('{appsDir.Replace("'", "''")}').TrimEnd('\', '/') + '\'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
try {{
    foreach ($entry in $zip.Entries) {{
        $dest = [System.IO.Path]::GetFullPath((Join-Path $appsDir $entry.FullName))
        if (-not $dest.StartsWith($appsDir, [System.StringComparison]::OrdinalIgnoreCase)) {{
            throw ""Blocked Zip-Slip entry outside Apps folder: $($entry.FullName)""
        }}
    }}

    $targetDir = Join-Path $appsDir 'HCSWhisper'
    if (Test-Path $targetDir) {{ Remove-Item -Recurse -Force $targetDir }}

    foreach ($entry in $zip.Entries) {{
        $dest = [System.IO.Path]::GetFullPath((Join-Path $appsDir $entry.FullName))
        if ([string]::IsNullOrEmpty($entry.Name)) {{
            New-Item -ItemType Directory -Force -Path $dest | Out-Null
            continue
        }}
        $parent = [System.IO.Path]::GetDirectoryName($dest)
        if ($parent) {{ New-Item -ItemType Directory -Force -Path $parent | Out-Null }}
        [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $dest, $true)
    }}
}} finally {{
    $zip.Dispose()
}}

Remove-Item -Force '{engineStamp.Replace("'", "''")}' -ErrorAction SilentlyContinue
Remove-Item -Recurse -Force '{privateStageDir.Replace("'", "''")}' -ErrorAction SilentlyContinue
{(isSteam ? "explorer.exe 'steam://rungameid/3046550'" : $"Start-Process -FilePath '{vaExe.Replace("'", "''")}' -WorkingDirectory '{vaRoot.Replace("'", "''")}'")}
";
                File.WriteAllText(updaterScript, psContent);

                Process.Start(new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File \"{updaterScript}\"",
                    UseShellExecute = false,
                    CreateNoWindow = true
                });

                requestVoiceAttackClose?.Invoke();
            }
            catch
            {
                try { if (Directory.Exists(privateStageDir)) Directory.Delete(privateStageDir, recursive: true); } catch { }
                throw;
            }
        }
    }

    internal sealed class UpdatePromptDialog : Form
    {
        private readonly ReleaseUpdateInfo _info;
        private readonly HcsConfig _config;
        private readonly string _pluginDir;
        private readonly Action _requestVaClose;
        private readonly Action<string, string> _log;

        private readonly Label _lblStatus;
        private readonly Button _btnUpdate;
        private readonly Button _btnLater;
        private readonly Button _btnSkip;

        public UpdatePromptDialog(
            ReleaseUpdateInfo info,
            HcsConfig config,
            string pluginDir,
            Action requestVaClose,
            Action<string, string> log)
        {
            _info = info;
            _config = config;
            _pluginDir = pluginDir;
            _requestVaClose = requestVaClose;
            _log = log;

            Text = $"HCSWhisper Update Available — v{info.LatestVersion}";
            Size = new Size(520, 360);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            TopMost = true;
            BackColor = Color.FromArgb(20, 24, 33);
            ForeColor = Color.FromArgb(235, 240, 248);
            Font = new Font("Segoe UI", 9.5f);
            Icon = SettingsForm.CreateDynamicAppIcon(false);

            var lblTitle = new Label
            {
                Text = $"A new version of HCSWhisper is available! (v{HcsVersion.Current} → v{info.LatestVersion})",
                ForeColor = Color.FromArgb(56, 189, 248),
                Font = new Font("Segoe UI Semibold", 10.5f),
                AutoSize = false,
                Location = new Point(18, 16),
                Size = new Size(470, 26)
            };

            var txtNotes = new RichTextBox
            {
                Location = new Point(18, 48),
                Size = new Size(468, 195),
                ReadOnly = true,
                BorderStyle = BorderStyle.None,
                BackColor = Color.FromArgb(29, 35, 48),
                ForeColor = Color.FromArgb(220, 228, 240),
                Font = new Font("Segoe UI", 9f),
                Text = string.IsNullOrWhiteSpace(info.ReleaseNotes)
                    ? $"HCSWhisper v{info.LatestVersion} is ready to install."
                    : info.ReleaseNotes
            };

            _lblStatus = new Label
            {
                Location = new Point(18, 252),
                Size = new Size(468, 22),
                ForeColor = Color.FromArgb(148, 163, 184),
                Text = "Click 'Update & Restart' to verify SHA-256 and install cleanly."
            };

            _btnUpdate = CreateBtn("Update && Restart VoiceAttack", new Point(18, 282), 220, Color.FromArgb(14, 116, 144));
            _btnLater = CreateBtn("Remind Me Later", new Point(248, 282), 125, Color.FromArgb(38, 47, 66));
            _btnSkip = CreateBtn("Skip Version", new Point(381, 282), 105, Color.FromArgb(38, 47, 66));

            _btnUpdate.Click += async (_, _) => await RunUpdateAsync();
            _btnLater.Click += (_, _) => Close();
            _btnSkip.Click += (_, _) =>
            {
                _config.SkippedUpdateVersion = _info.LatestVersion;
                _config.Save();
                Close();
            };

            Controls.AddRange(new Control[] { lblTitle, txtNotes, _lblStatus, _btnUpdate, _btnLater, _btnSkip });
        }

        private async Task RunUpdateAsync()
        {
            _btnUpdate.Enabled = false;
            _btnLater.Enabled = false;
            _btnSkip.Enabled = false;

            try
            {
                await AutoUpdater.DownloadAndLaunchUpdaterAsync(
                    _info,
                    _pluginDir,
                    msg =>
                    {
                        if (!IsDisposed)
                            BeginInvoke(new Action(() => _lblStatus.Text = msg));
                    },
                    _requestVaClose);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"HCSWhisper auto-update error: {ex.Message}", "red");
                if (!IsDisposed)
                {
                    _lblStatus.ForeColor = Color.FromArgb(248, 113, 113);
                    _lblStatus.Text = "Update failed: " + ex.Message;
                    _btnUpdate.Enabled = true;
                    _btnLater.Enabled = true;
                }
            }
        }

        private static Button CreateBtn(string text, Point loc, int width, Color bg)
        {
            var b = new Button
            {
                Text = text,
                Location = loc,
                Size = new Size(width, 32),
                FlatStyle = FlatStyle.Flat,
                BackColor = bg,
                ForeColor = Color.White,
                Cursor = Cursors.Hand
            };
            b.FlatAppearance.BorderColor = Color.FromArgb(71, 85, 105);
            return b;
        }
    }
}

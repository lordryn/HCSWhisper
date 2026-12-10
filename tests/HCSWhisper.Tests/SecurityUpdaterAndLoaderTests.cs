using System.IO.Compression;
using System.Text;
using Xunit;

namespace HCSWhisper.Tests;

public sealed class SecurityUpdaterAndLoaderTests
{
    [Fact]
    public void AutoUpdater_EnforcesStrictHttpsGitHubOrigins()
    {
        Assert.True(AutoUpdater.IsAllowedReleaseOrigin("https://github.com/lordryn/HCSWhisper/releases/download/v1.3.2/HCSWhisper-win-x64.zip"));
        Assert.True(AutoUpdater.IsAllowedReleaseOrigin("https://objects.githubusercontent.com/github-production-release-asset-2e65be/12345/asset.zip"));
        Assert.True(AutoUpdater.IsAllowedReleaseOrigin("https://release-assets.githubusercontent.com/github-production-release-asset/12345/asset.zip"));

        // Reject HTTP, other GitHub repos, and arbitrary external hosts
        Assert.False(AutoUpdater.IsAllowedReleaseOrigin("http://github.com/lordryn/HCSWhisper/releases/download/v1.3.2/HCSWhisper-win-x64.zip"));
        Assert.False(AutoUpdater.IsAllowedReleaseOrigin("https://github.com/evil-fork/HCSWhisper/releases/download/v1.3.2/HCSWhisper-win-x64.zip"));
        Assert.False(AutoUpdater.IsAllowedReleaseOrigin("https://attacker.example.com/lordryn/HCSWhisper/HCSWhisper-win-x64.zip"));
    }

    [Fact]
    public void AutoUpdater_ParsesGitHubApiDigestAndSidecarSha256()
    {
        const string expected = "c6bb782a264b2b98faed0925f8b279982e2876999f9b04c418f70a3f1157fde9";

        Assert.True(AutoUpdater.TryParseSha256Digest($"sha256:{expected.ToUpperInvariant()}", out var fromApi));
        Assert.Equal(expected, fromApi);

        Assert.True(AutoUpdater.TryParseSha256Digest($"{expected}  HCSWhisper-win-x64.zip\n", out var fromSidecar));
        Assert.Equal(expected, fromSidecar);

        Assert.False(AutoUpdater.TryParseSha256Digest("sha256:12345", out _));
        Assert.False(AutoUpdater.TryParseSha256Digest("not-a-valid-sha256-digest-at-all-zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz", out _));
    }

    [Fact]
    public void ZipExtraction_AbortsOnZipSlipTraversal_WithoutWritingOutsideRoot()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"hcsw_zip_{Guid.NewGuid():N}");
        var appsDir = Path.Combine(tempRoot, "Apps");
        Directory.CreateDirectory(appsDir);
        var zipPath = Path.Combine(tempRoot, "malicious.zip");
        var escapedTarget = Path.Combine(tempRoot, "escaped.dll");

        try
        {
            using (var fs = File.Create(zipPath))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                var safeEntry = zip.CreateEntry("HCSWhisper/ok.txt");
                using (var sw = new StreamWriter(safeEntry.Open(), Encoding.UTF8))
                {
                    sw.Write("safe");
                }

                var evilEntry = zip.CreateEntry("../escaped.dll");
                using (var sw = new StreamWriter(evilEntry.Open(), Encoding.UTF8))
                {
                    sw.Write("pwned");
                }
            }

            Assert.Throws<InvalidDataException>(() => AutoUpdater.ValidateAndExtractZipSafely(zipPath, appsDir));
            Assert.Throws<InvalidDataException>(() => HcsWhisperPlugin.ExtractZipArchiveSafely(zipPath, appsDir));
            Assert.False(File.Exists(escapedTarget));
            // Pre-pass validation must abort before writing even earlier entries!
            Assert.False(File.Exists(Path.Combine(appsDir, "HCSWhisper", "ok.txt")));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Loader_VerifiesEnginePakSha256_AndDetectsSameLengthTampering()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"hcsw_pak_{Guid.NewGuid():N}");
        var pluginDir = Path.Combine(tempRoot, "Plugin");
        var engineDir = Path.Combine(tempRoot, "Engine");
        Directory.CreateDirectory(pluginDir);

        try
        {
            var pakPath = Path.Combine(pluginDir, "engine.pak");
            CreateFakeEnginePak(pakPath, "ORIGINAL_PAYLOAD_1234");

            HcsWhisperPlugin.ExtractEngineBundle(pluginDir, engineDir);
            var stamp1 = File.ReadAllText(Path.Combine(engineDir, ".bundle-version")).Trim();
            Assert.StartsWith("1.3.2:sha256:", stamp1, StringComparison.Ordinal);
            Assert.Equal("ORIGINAL_PAYLOAD_1234", File.ReadAllText(Path.Combine(engineDir, "HCSWhisper.Core.dll")));

            // Replace engine.pak with a DIFFERENT archive of the EXACT SAME payload length!
            // Old byte-length stamp check would have missed this; SHA-256 check MUST detect and re-extract!
            var oldPakLen = new FileInfo(pakPath).Length;
            CreateFakeEnginePak(pakPath, "UPDATED__PAYLOAD_5678");
            Assert.Equal(oldPakLen, new FileInfo(pakPath).Length);

            HcsWhisperPlugin.ExtractEngineBundle(pluginDir, engineDir);
            var stamp2 = File.ReadAllText(Path.Combine(engineDir, ".bundle-version")).Trim();
            Assert.NotEqual(stamp1, stamp2);
            Assert.Equal("UPDATED__PAYLOAD_5678", File.ReadAllText(Path.Combine(engineDir, "HCSWhisper.Core.dll")));
        }
        finally
        {
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static void CreateFakeEnginePak(string pakPath, string corePayloadFixedLen)
    {
        using var fs = File.Create(pakPath);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

        var e1 = zip.CreateEntry("HCSWhisper.Core.dll", CompressionLevel.NoCompression);
        using (var sw = new StreamWriter(e1.Open(), new UTF8Encoding(false)))
        {
            sw.Write(corePayloadFixedLen);
        }

        var e2 = zip.CreateEntry("Whisper.net.dll", CompressionLevel.NoCompression);
        using (var sw = new StreamWriter(e2.Open(), new UTF8Encoding(false)))
        {
            sw.Write("WHISPER_STUB");
        }
    }
}

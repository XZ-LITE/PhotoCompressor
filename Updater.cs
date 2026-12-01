using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PhotoCompressorWinUI
{
    public sealed class UpdateReleaseInfo
    {
        public string TagName { get; set; }
        public Version ParsedVersion { get; set; }
        public string ReleaseName { get; set; }
        public string ReleaseNotes { get; set; }
        public string HtmlUrl { get; set; }
        public string AssetName { get; set; }
        public string AssetDownloadUrl { get; set; }
        public long AssetSizeBytes { get; set; }
        public bool IsNewer { get; set; }
    }

    public static class GitHubUpdater
    {
        public const string CurrentVersionText = "1.0.0";
        public static readonly Version CurrentVersion = new Version(1, 0, 0);

        private static readonly Regex RepoSlugRegex =
            new Regex(@"^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$", RegexOptions.Compiled);

        private static readonly HttpClient Http = CreateClient();

        private static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            client.DefaultRequestHeaders.UserAgent.Add(
                new ProductInfoHeaderValue("PhotoCompressor", CurrentVersionText));
            client.DefaultRequestHeaders.Accept.Add(
                new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            return client;
        }

        public static bool IsPortableMode =>
            File.Exists(Path.Combine(AppContext.BaseDirectory, ".portable"));

        public static bool IsValidRepoSlug(string repo) =>
            !string.IsNullOrWhiteSpace(repo) && RepoSlugRegex.IsMatch(repo.Trim());

        private static Version ParseVersion(string tag)
        {
            if (string.IsNullOrWhiteSpace(tag)) return null;
            string cleaned = tag.Trim().TrimStart('v', 'V');
            int dashIdx = cleaned.IndexOf('-');
            if (dashIdx > 0) cleaned = cleaned.Substring(0, dashIdx);
            Version v;
            return Version.TryParse(cleaned, out v) ? v : null;
        }

        public static async Task<UpdateReleaseInfo> CheckLatestReleaseAsync(string repoSlug, CancellationToken ct)
        {
            if (!IsValidRepoSlug(repoSlug))
            {
                throw new ArgumentException("Укажите репозиторий в формате владелец/репозиторий (например, XZ-L1TE/PhotoCompressor).");
            }

            string url = $"https://api.github.com/repos/{repoSlug.Trim()}/releases/latest";
            using var resp = await Http.GetAsync(url, ct);

            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                throw new InvalidOperationException("Релизы в указанном репозитории не найдены (404). Проверьте имя репозитория и наличие опубликованного Release.");
            }
            if (!resp.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"GitHub API вернул ошибку: {(int)resp.StatusCode} ({resp.ReasonPhrase}).");
            }

            string json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string tag = root.TryGetProperty("tag_name", out var tagProp) ? tagProp.GetString() : "";
            string name = root.TryGetProperty("name", out var nameProp) ? nameProp.GetString() : tag;
            string body = root.TryGetProperty("body", out var bodyProp) ? bodyProp.GetString() : "";
            string htmlUrl = root.TryGetProperty("html_url", out var urlProp) ? urlProp.GetString() : $"https://github.com/{repoSlug.Trim()}/releases";

            Version parsed = ParseVersion(tag);
            bool isNewer = parsed != null && parsed > CurrentVersion;

            string bestAssetName = null;
            string bestAssetUrl = null;
            long bestAssetSize = 0;

            if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
            {
                bool portable = IsPortableMode;
                int bestScore = -1;

                foreach (var asset in assetsProp.EnumerateArray())
                {
                    string aName = asset.TryGetProperty("name", out var an) ? an.GetString() : "";
                    string aUrl = asset.TryGetProperty("browser_download_url", out var au) ? au.GetString() : "";
                    long aSize = asset.TryGetProperty("size", out var az) ? az.GetInt64() : 0;

                    if (string.IsNullOrEmpty(aName) || string.IsNullOrEmpty(aUrl)) continue;
                    string lower = aName.ToLowerInvariant();

                    int score = -1;
                    if (portable)
                    {
                        if (lower.EndsWith(".zip") && lower.Contains("portable")) score = 100;
                        else if (lower.EndsWith(".zip")) score = 50;
                    }
                    else
                    {
                        if (lower.EndsWith(".exe") && lower.Contains("setup")) score = 100;
                        else if (lower.EndsWith(".exe")) score = 50;
                    }

                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestAssetName = aName;
                        bestAssetUrl = aUrl;
                        bestAssetSize = aSize;
                    }
                }
            }

            return new UpdateReleaseInfo
            {
                TagName = tag,
                ParsedVersion = parsed,
                ReleaseName = string.IsNullOrWhiteSpace(name) ? tag : name,
                ReleaseNotes = string.IsNullOrWhiteSpace(body) ? "Описание изменений не указано." : body,
                HtmlUrl = htmlUrl,
                AssetName = bestAssetName,
                AssetDownloadUrl = bestAssetUrl,
                AssetSizeBytes = bestAssetSize,
                IsNewer = isNewer
            };
        }

        public static async Task DownloadAndApplyUpdateAsync(
            UpdateReleaseInfo release,
            IProgress<double> progress,
            CancellationToken ct)
        {
            if (release == null || string.IsNullOrEmpty(release.AssetDownloadUrl))
            {
                throw new InvalidOperationException("В релизе не найден подходящий файл для скачивания.");
            }

            string tempRoot = Path.Combine(Path.GetTempPath(), "PhotoCompressorUpdate");
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, true); } catch { }
            }
            Directory.CreateDirectory(tempRoot);

            string safeFileName = Path.GetFileName(release.AssetName ?? (IsPortableMode ? "update.zip" : "Setup.exe"));
            string downloadPath = Path.Combine(tempRoot, safeFileName);

            using (var resp = await Http.GetAsync(release.AssetDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                long total = resp.Content.Headers.ContentLength ?? release.AssetSizeBytes;

                using var srcStream = await resp.Content.ReadAsStreamAsync(ct);
                using var dstStream = File.Create(downloadPath);

                byte[] buffer = new byte[81920];
                long readTotal = 0;
                int read;
                while ((read = await srcStream.ReadAsync(buffer, 0, buffer.Length, ct)) > 0)
                {
                    await dstStream.WriteAsync(buffer, 0, read, ct);
                    readTotal += read;
                    if (total > 0)
                    {
                        progress?.Report(Math.Min(100.0, (readTotal * 100.0) / total));
                    }
                }
            }

            progress?.Report(100.0);

            if (IsPortableMode && downloadPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                ApplyPortableZipUpdate(downloadPath, tempRoot);
            }
            else
            {
                Process.Start(new ProcessStartInfo(downloadPath) { UseShellExecute = true });
            }
        }

        private static void ApplyPortableZipUpdate(string zipPath, string tempRoot)
        {
            string extractDir = Path.Combine(tempRoot, "extracted");
            ZipFile.ExtractToDirectory(zipPath, extractDir, true);

            string sourceDir = extractDir;
            string directExe = Path.Combine(extractDir, "PhotoCompressorWinUI.exe");
            if (!File.Exists(directExe))
            {
                foreach (string found in Directory.EnumerateFiles(extractDir, "PhotoCompressorWinUI.exe", SearchOption.AllDirectories))
                {
                    sourceDir = Path.GetDirectoryName(found);
                    break;
                }
            }

            if (!File.Exists(Path.Combine(sourceDir, "PhotoCompressorWinUI.exe")))
            {
                throw new InvalidOperationException("В скачанном архиве не найден файл PhotoCompressorWinUI.exe.");
            }

            string targetDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string exeToLaunch = Path.Combine(targetDir, "PhotoCompressorWinUI.exe");
            int pid = Process.GetCurrentProcess().Id;

            string scriptPath = Path.Combine(tempRoot, "apply_update.cmd");
            var sb = new StringBuilder();
            sb.AppendLine("@echo off");
            sb.AppendLine("chcp 65001 >NUL");
            sb.AppendLine("setlocal");
            sb.AppendLine(":waitloop");
            sb.AppendLine($"tasklist /FI \"PID eq {pid}\" 2>NUL | find /I \"{pid}\" >NUL");
            sb.AppendLine("if \"%ERRORLEVEL%\"==\"0\" (");
            sb.AppendLine("  timeout /t 1 /nobreak >NUL");
            sb.AppendLine("  goto waitloop");
            sb.AppendLine(")");
            sb.AppendLine($"xcopy \"{sourceDir}\\*\" \"{targetDir}\\\" /E /Y /I /Q >NUL");
            sb.AppendLine($"start \"\" \"{exeToLaunch}\"");
            sb.AppendLine($"rmdir /S /Q \"{tempRoot}\"");
            File.WriteAllText(scriptPath, sb.ToString(), new UTF8Encoding(false));

            Process.Start(new ProcessStartInfo("cmd.exe", $"/C \"{scriptPath}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false
            });
        }
    }
}

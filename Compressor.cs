using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.Processing;
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace PhotoCompressorWinUI
{
    public enum OutputFormat
    {
        Jpeg,
        WebP,
        KeepOriginal
    }

    public sealed class CompressionSettings
    {
        public long TargetKb { get; set; } = 500;
        public int MinQuality { get; set; } = 55;
        public int MaxQuality { get; set; } = 95;
        public OutputFormat Format { get; set; } = OutputFormat.Jpeg;
        public int? MaxDimension { get; set; } = 2560;
        public bool AutoDownscale { get; set; } = true;
        public bool StripMetadata { get; set; } = true;
        public bool IncludeSubfolders { get; set; } = false;
        public string OutputDir { get; set; } = null;
        public string Suffix { get; set; } = "_compressed";
        public bool Overwrite { get; set; } = true;
        public int ThemeMode { get; set; } = 0; // 0=System, 1=Light, 2=Dark
        public string GitHubRepo { get; set; } = "XZ-LITE/PhotoCompressor";
        public bool CheckUpdatesOnStartup { get; set; } = true;

        public CompressionSettings Clone()
        {
            return (CompressionSettings)MemberwiseClone();
        }

        private static string SettingsFilePath =>
            File.Exists(Path.Combine(AppContext.BaseDirectory, ".portable"))
                ? Path.Combine(AppContext.BaseDirectory, "settings.json")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PhotoCompressor", "settings.json");

        public static CompressionSettings Load()
        {
            try
            {
                string path = SettingsFilePath;
                if (File.Exists(path))
                {
                    string json = File.ReadAllText(path);
                    var loaded = JsonSerializer.Deserialize<CompressionSettings>(json);
                    if (loaded != null) return loaded;
                }
            }
            catch { }
            return new CompressionSettings();
        }

        public void Save()
        {
            try
            {
                string path = SettingsFilePath;
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string json = JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(path, json);
            }
            catch { }
        }
    }

    public sealed class CompressionResult
    {
        public string OutputPath;
        public long OrigBytes;
        public long OutBytes;
        public Size OrigDims;
        public Size OutDims;
        public int? UsedQuality;
        public bool HitTarget;
        public string CodecName;
    }

    internal enum TargetCodec
    {
        Jpeg,
        WebP,
        Png
    }

    public static class ImageCompressor
    {
        private static readonly string[] SupportedExts =
            { ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".tif", ".tiff", ".gif" };
        private static readonly object OutputWriteLock = new object();

        public static bool IsSupportedImage(string path)
        {
            string ext = Path.GetExtension(path);
            if (string.IsNullOrEmpty(ext)) return false;
            return SupportedExts.Contains(ext.ToLowerInvariant());
        }

        private static TargetCodec ResolveCodec(OutputFormat format, IImageFormat origFormat)
        {
            switch (format)
            {
                case OutputFormat.WebP: return TargetCodec.WebP;
                case OutputFormat.KeepOriginal:
                    if (origFormat is WebpFormat) return TargetCodec.WebP;
                    if (origFormat is PngFormat) return TargetCodec.Png;
                    return TargetCodec.Jpeg;
                default:
                    return TargetCodec.Jpeg;
            }
        }

        private static string GetCodecExt(TargetCodec codec)
        {
            switch (codec)
            {
                case TargetCodec.WebP: return ".webp";
                case TargetCodec.Png: return ".png";
                default: return ".jpg";
            }
        }

        private static string GetCodecLabel(TargetCodec codec)
        {
            switch (codec)
            {
                case TargetCodec.WebP: return "WebP";
                case TargetCodec.Png: return "PNG";
                default: return "JPEG";
            }
        }

        private static byte[] EncodeWithQuality(Image img, TargetCodec codec, int quality)
        {
            using var ms = new MemoryStream();
            switch (codec)
            {
                case TargetCodec.WebP:
                    img.Save(ms, new WebpEncoder
                    {
                        FileFormat = WebpFileFormatType.Lossy,
                        Quality = quality
                    });
                    break;
                case TargetCodec.Png:
                    img.Save(ms, new PngEncoder
                    {
                        CompressionLevel = PngCompressionLevel.BestCompression
                    });
                    break;
                default:
                    img.Save(ms, new JpegEncoder
                    {
                        Quality = quality
                    });
                    break;
            }
            return ms.ToArray();
        }

        private static void FindBestQuality(
            Image img, TargetCodec codec, int minQ, int maxQ, long targetBytes,
            CancellationToken ct, out byte[] bestData, out int? bestQuality)
        {
            if (codec == TargetCodec.Png)
            {
                bestData = EncodeWithQuality(img, codec, 100);
                bestQuality = null;
                return;
            }

            minQ = Math.Max(10, Math.Min(95, minQ));
            maxQ = Math.Max(minQ, Math.Min(98, maxQ));

            ct.ThrowIfCancellationRequested();
            byte[] maxData = EncodeWithQuality(img, codec, maxQ);
            if (maxData.Length <= targetBytes)
            {
                bestData = maxData;
                bestQuality = maxQ;
                return;
            }

            ct.ThrowIfCancellationRequested();
            byte[] minData = EncodeWithQuality(img, codec, minQ);
            if (minData.Length > targetBytes)
            {
                bestData = minData;
                bestQuality = minQ;
                return;
            }

            int lo = minQ;
            int hi = maxQ;
            bestData = minData;
            bestQuality = minQ;

            while (lo <= hi)
            {
                ct.ThrowIfCancellationRequested();
                int mid = lo + (hi - lo) / 2;
                byte[] data = EncodeWithQuality(img, codec, mid);
                if (data.Length <= targetBytes)
                {
                    bestData = data;
                    bestQuality = mid;
                    lo = mid + 1;
                }
                else
                {
                    hi = mid - 1;
                }
            }
        }

        private static string BuildOutputPath(string inputPath, TargetCodec codec, CompressionSettings settings)
        {
            string stem = Path.GetFileNameWithoutExtension(inputPath);
            string ext = GetCodecExt(codec);
            string dir = string.IsNullOrWhiteSpace(settings.OutputDir)
                ? (Path.GetDirectoryName(inputPath) ?? ".")
                : settings.OutputDir;

            string rawSuffix = settings.Suffix ?? string.Empty;
            foreach (char invalid in Path.GetInvalidFileNameChars())
            {
                rawSuffix = rawSuffix.Replace(invalid.ToString(), string.Empty);
            }
            string suffix = string.IsNullOrWhiteSpace(settings.OutputDir) && string.IsNullOrEmpty(rawSuffix)
                ? "_compressed"
                : rawSuffix;

            string candidate = Path.Combine(dir, stem + suffix + ext);
            if (!settings.Overwrite || string.Equals(candidate, inputPath, StringComparison.OrdinalIgnoreCase))
            {
                int idx = 1;
                while (File.Exists(candidate) || string.Equals(candidate, inputPath, StringComparison.OrdinalIgnoreCase))
                {
                    candidate = Path.Combine(dir, $"{stem}{suffix}_{idx}{ext}");
                    idx++;
                }
            }
            return candidate;
        }

        public static CompressionResult CompressImage(string inputPath, CompressionSettings settings, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            long origBytes = new FileInfo(inputPath).Length;
            long targetBytes = Math.Max(10, settings.TargetKb) * 1024L;

            IImageFormat origFormat = Image.DetectFormat(inputPath);
            using Image img = Image.Load(inputPath);
            img.Mutate(x => x.AutoOrient());

            if (settings.StripMetadata)
            {
                img.Metadata.ExifProfile = null;
                img.Metadata.IptcProfile = null;
                img.Metadata.XmpProfile = null;
            }

            Size origDims = img.Size;

            if (settings.MaxDimension.HasValue && settings.MaxDimension.Value > 0)
            {
                int longest = Math.Max(img.Width, img.Height);
                if (longest > settings.MaxDimension.Value)
                {
                    double scale = (double)settings.MaxDimension.Value / longest;
                    int nw = Math.Max(1, (int)Math.Round(img.Width * scale));
                    int nh = Math.Max(1, (int)Math.Round(img.Height * scale));
                    img.Mutate(x => x.Resize(nw, nh, KnownResamplers.Lanczos3));
                }
            }

            TargetCodec codec = ResolveCodec(settings.Format, origFormat);
            FindBestQuality(img, codec, settings.MinQuality, settings.MaxQuality, targetBytes,
                ct, out byte[] bestData, out int? usedQuality);

            if (bestData.Length > targetBytes && settings.AutoDownscale)
            {
                for (int step = 0; step < 10; step++)
                {
                    ct.ThrowIfCancellationRequested();
                    int longest = Math.Max(img.Width, img.Height);
                    if (longest <= 400) break;

                    int nw = Math.Max(1, (int)Math.Round(img.Width * 0.85));
                    int nh = Math.Max(1, (int)Math.Round(img.Height * 0.85));
                    img.Mutate(x => x.Resize(nw, nh, KnownResamplers.Lanczos3));

                    FindBestQuality(img, codec, settings.MinQuality, settings.MaxQuality, targetBytes,
                        ct, out bestData, out usedQuality);

                    if (bestData.Length <= targetBytes) break;
                }
            }

            ct.ThrowIfCancellationRequested();
            string outPath;
            lock (OutputWriteLock)
            {
                outPath = BuildOutputPath(inputPath, codec, settings);
                string outDir = Path.GetDirectoryName(outPath);
                if (!string.IsNullOrEmpty(outDir))
                {
                    Directory.CreateDirectory(outDir);
                }
                File.WriteAllBytes(outPath, bestData);
            }

            return new CompressionResult
            {
                OutputPath = outPath,
                OrigBytes = origBytes,
                OutBytes = bestData.Length,
                OrigDims = origDims,
                OutDims = img.Size,
                UsedQuality = usedQuality,
                HitTarget = bestData.Length <= targetBytes,
                CodecName = GetCodecLabel(codec)
            };
        }
    }
}

using System.IO;
using System.IO.Compression;
using System.Net.Http;

namespace VoiceToHotkey.Services;

public record ModelDownloadProgress(string Message, double Percentage);

public sealed class ModelManagerService
{
    // Spanish: Moonshine v2 Spanish Base Quantized (2026) — Whisper-grade Latin American & Global Spanish accuracy in ~120-250ms!
    public const string SpanishModelFolderName = "sherpa-onnx-moonshine-base-es";

    // English: Vosk Small EN — Constrained grammar recognizer
    public const string EnglishModelFolderName = "vosk-model-small-en-us-0.15";

    private const string SpanishMoonshineBaseUrl =
        "https://huggingface.co/csukuangfj2/sherpa-onnx-moonshine-base-es-quantized-2026-02-27/resolve/main";

    public const string EnglishModelUrl =
        "https://alphacephei.com/vosk/models/vosk-model-small-en-us-0.15.zip";

    private static readonly (string FileName, double Weight, int MinBytes)[] SpanishMoonshineFiles =
    [
        ("tokens.txt", 0.02, 10000),
        ("encoder_model.ort", 0.33, 5000000),
        ("decoder_model_merged.ort", 0.65, 10000000)
    ];

    public string ModelsRootDirectory { get; }
    public string SpanishModelPath => Path.Combine(ModelsRootDirectory, SpanishModelFolderName);
    public string EnglishModelPath => Path.Combine(ModelsRootDirectory, EnglishModelFolderName);

    public ModelManagerService(string dataDirectory)
    {
        ModelsRootDirectory = Path.Combine(dataDirectory, "models");
        Directory.CreateDirectory(ModelsRootDirectory);
    }

    public bool IsSpanishModelInstalled() =>
        Directory.Exists(SpanishModelPath)
        && SpanishMoonshineFiles.All(f =>
        {
            var p = Path.Combine(SpanishModelPath, f.FileName);
            return File.Exists(p) && new FileInfo(p).Length >= f.MinBytes;
        });

    public bool IsEnglishModelInstalled() =>
        Directory.Exists(EnglishModelPath)
        && Directory.Exists(Path.Combine(EnglishModelPath, "am"))
        && Directory.Exists(Path.Combine(EnglishModelPath, "conf"));

    public bool AreAllModelsInstalled() => IsSpanishModelInstalled() && IsEnglishModelInstalled();

    public async Task EnsureModelsInstalledAsync(
        IProgress<ModelDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(12) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("VoiceToHotkey/2.0");

        double esSpan = IsEnglishModelInstalled() ? 100.0 : 62.0;

        if (!IsSpanishModelInstalled())
        {
            await DownloadMoonshineSpanishAsync(http, basePercent: 0, spanPercent: esSpan, progress, cancellationToken);
        }

        if (!IsEnglishModelInstalled())
        {
            double enBase = esSpan >= 100.0 ? 0.0 : 62.0;
            double enSpan = 100.0 - enBase;
            await DownloadAndExtractZipModelAsync(
                http,
                EnglishModelUrl,
                EnglishModelFolderName,
                "Inglés (EN)",
                enBase,
                enSpan,
                progress,
                cancellationToken);
        }

        progress?.Report(new ModelDownloadProgress("Motores Moonshine ES y Vosk EN listos.", 100));
    }

    private async Task DownloadMoonshineSpanishAsync(
        HttpClient http,
        double basePercent,
        double spanPercent,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(SpanishModelPath);
        double cumulativeWeight = 0.0;

        foreach (var (fileName, weight, minBytes) in SpanishMoonshineFiles)
        {
            var destPath = Path.Combine(SpanishModelPath, fileName);
            if (File.Exists(destPath) && new FileInfo(destPath).Length >= minBytes)
            {
                cumulativeWeight += weight;
                continue;
            }

            var tempPath = destPath + ".part";
            var url = $"{SpanishMoonshineBaseUrl}/{fileName}";

            try
            {
                progress?.Report(new ModelDownloadProgress(
                    $"Descargando Moonshine Español ({fileName})...",
                    basePercent + cumulativeWeight * spanPercent));

                using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                response.EnsureSuccessStatusCode();

                var totalBytes = response.Content.Headers.ContentLength ?? -1L;
                await using (var netStream = await response.Content.ReadAsStreamAsync(ct))
                await using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    var buffer = new byte[81920];
                    long totalRead = 0;
                    int read;

                    while ((read = await netStream.ReadAsync(buffer, ct)) > 0)
                    {
                        await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
                        totalRead += read;

                        if (totalBytes > 0)
                        {
                            var fileFraction = (double)totalRead / totalBytes;
                            var pct = basePercent + (cumulativeWeight + fileFraction * weight) * spanPercent;
                            var mbRead = totalRead / (1024.0 * 1024.0);
                            var mbTotal = totalBytes / (1024.0 * 1024.0);
                            progress?.Report(new ModelDownloadProgress(
                                $"Descargando Moonshine ES ({fileName}): {mbRead:F1} / {mbTotal:F1} MB",
                                pct));
                        }
                    }
                }

                File.Move(tempPath, destPath, overwrite: true);
                cumulativeWeight += weight;
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    try { File.Delete(tempPath); } catch { /* ignore */ }
                }
            }
        }
    }

    private async Task DownloadAndExtractZipModelAsync(
        HttpClient http,
        string url,
        string expectedFolderName,
        string displayLabel,
        double basePercent,
        double spanPercent,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken ct)
    {
        Directory.CreateDirectory(ModelsRootDirectory);
        var zipPath = Path.Combine(ModelsRootDirectory, $"{expectedFolderName}.zip.part");

        try
        {
            progress?.Report(new ModelDownloadProgress($"Conectando para descargar modelo {displayLabel}...", basePercent));

            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();

            var totalBytes = response.Content.Headers.ContentLength ?? -1L;
            await using (var netStream = await response.Content.ReadAsStreamAsync(ct))
            await using (var fileStream = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long totalRead = 0;
                int read;

                while ((read = await netStream.ReadAsync(buffer, ct)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
                    totalRead += read;

                    if (totalBytes > 0)
                    {
                        var fraction = (double)totalRead / totalBytes;
                        var pct = basePercent + (fraction * spanPercent * 0.85);
                        var mbRead = totalRead / (1024.0 * 1024.0);
                        var mbTotal = totalBytes / (1024.0 * 1024.0);
                        progress?.Report(new ModelDownloadProgress(
                            $"Descargando modelo {displayLabel}: {mbRead:F1} / {mbTotal:F1} MB",
                            pct));
                    }
                }
            }

            progress?.Report(new ModelDownloadProgress(
                $"Descomprimiendo modelo {displayLabel}...",
                basePercent + spanPercent * 0.90));

            var targetDir = Path.Combine(ModelsRootDirectory, expectedFolderName);
            if (Directory.Exists(targetDir))
                Directory.Delete(targetDir, recursive: true);

            await Task.Run(() => ZipFile.ExtractToDirectory(zipPath, ModelsRootDirectory, overwriteFiles: true), ct);
        }
        finally
        {
            if (File.Exists(zipPath))
            {
                try { File.Delete(zipPath); } catch { /* ignore */ }
            }
        }
    }
}

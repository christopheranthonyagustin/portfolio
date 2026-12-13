using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Mindora.Core;
using Mindora.Core.Model;
using Mindora.Core.Options;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Mindora.Infrastructure.Extraction;

/// <summary>
/// Image-to-text via the OCR engine built into Windows 10/11 (Windows.Media.Ocr). No download or paid API.
/// The existing AI-Assistant project has no image-to-text implementation to reuse (see ADR-0005);
/// any future implementation can be plugged in through <see cref="IImageToText"/>.
/// </summary>
public sealed class WindowsOcrImageToText(MediaOptions options) : IImageToText
{
    public string Name => "windows-media-ocr";

    public Task<bool> IsAvailableAsync(CancellationToken ct) => Task.FromResult(CreateEngine() is not null);

    private OcrEngine? CreateEngine()
    {
        try
        {
            var lang = new Language(options.OcrLanguage);
            return OcrEngine.IsLanguageSupported(lang) ? OcrEngine.TryCreateFromLanguage(lang) : OcrEngine.TryCreateFromUserProfileLanguages();
        }
        catch
        {
            return null;
        }
    }

    public async Task<ExtractionResult> ExtractAsync(string imagePath, CancellationToken ct)
    {
        var engine = CreateEngine();
        if (engine is null) return ExtractionResult.Fail(Name, "No Windows OCR language pack is installed.", MediaStatus.Unavailable);
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(imagePath));
            using IRandomAccessStream stream = await file.OpenAsync(FileAccessMode.Read);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            SoftwareBitmap bitmap;
            var max = OcrEngine.MaxImageDimension;
            if (decoder.PixelWidth > max || decoder.PixelHeight > max)
            {
                var scale = (double)max / Math.Max(decoder.PixelWidth, decoder.PixelHeight);
                var transform = new BitmapTransform
                {
                    ScaledWidth = (uint)(decoder.PixelWidth * scale), ScaledHeight = (uint)(decoder.PixelHeight * scale),
                    InterpolationMode = BitmapInterpolationMode.Fant
                };
                bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
                    ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
            }
            else
            {
                bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
            }
            using (bitmap)
            {
                ct.ThrowIfCancellationRequested();
                var result = await engine.RecognizeAsync(bitmap);
                var text = string.Join("\n", result.Lines.Select(l => l.Text));
                var meta = new Dictionary<string, string>
                {
                    ["width"] = decoder.PixelWidth.ToString(), ["height"] = decoder.PixelHeight.ToString(),
                    ["ocr_language"] = engine.RecognizerLanguage.LanguageTag, ["ocr_lines"] = result.Lines.Count.ToString(),
                    ["visual_description"] = "not available (no local vision model configured)"
                };
                if (text.Trim().Length < options.MinExtractedChars)
                    return ExtractionResult.Fail(Name, "OCR found no text in the image. No visual description model is configured, so nothing was extracted.", MediaStatus.Failed) with { Metadata = meta };
                return new ExtractionResult
                {
                    Success = true, Extractor = Name, Metadata = meta, MediaStatus = MediaStatus.Processed,
                    Segments = [new ExtractedSegment(text, "OCR text")], Urls = ExtractionText.Urls(text)
                };
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ExtractionResult.Fail(Name, "Image could not be decoded or recognized: " + ex.Message);
        }
    }
}

public sealed class ImageExtractor(IImageToText imageToText) : IExtractor
{
    public string Name => "image:" + imageToText.Name;
    public IReadOnlyCollection<string> Extensions => [".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff", ".webp"];
    public SourceKind Kind => SourceKind.Image;
    public Task<ExtractionResult> ExtractAsync(string path, CancellationToken ct) => imageToText.ExtractAsync(path, ct);
}

/// <summary>Runs external tools with timeouts; arguments are passed as a list (no shell interpolation).</summary>
public static class ProcessRunner
{
    public static async Task<(int ExitCode, string StdOut, string StdErr)> RunAsync(string exe, IEnumerable<string> args, TimeSpan timeout, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start " + exe);
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            await p.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(entireProcessTree: true); } catch { /* already exited */ }
            throw;
        }
        return (p.ExitCode, await stdout, await stderr);
    }
}

/// <summary>Audio/video transcription with whisper.cpp (local, no API). ffmpeg converts input to 16 kHz mono WAV.</summary>
public sealed class WhisperCppTranscriber(MediaOptions options, string tempRoot) : ITranscriber
{
    public string Name => "whisper.cpp";
    public bool IsAvailable => File.Exists(options.WhisperPath) && File.Exists(options.WhisperModelPath) && File.Exists(options.FfmpegPath);

    public async Task<ExtractionResult> TranscribeAsync(string mediaPath, CancellationToken ct)
    {
        if (!IsAvailable)
            return ExtractionResult.Fail(Name, "Transcription tools are not configured (whisper.cpp, model and ffmpeg paths). Media is referenced only.", MediaStatus.Unavailable);
        var work = Path.Combine(tempRoot, "transcribe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var wav = Path.Combine(work, "audio.wav");
            var (fx, _, ferr) = await ProcessRunner.RunAsync(options.FfmpegPath,
                ["-hide_banner", "-loglevel", "error", "-y", "-i", mediaPath, "-vn", "-ar", "16000", "-ac", "1", "-c:a", "pcm_s16le", wav], TimeSpan.FromMinutes(20), ct);
            if (fx != 0 || !File.Exists(wav))
                return ExtractionResult.Fail(Name, "ffmpeg could not decode audio: " + Truncate(ferr));
            var outBase = Path.Combine(work, "transcript");
            var (wx, _, werr) = await ProcessRunner.RunAsync(options.WhisperPath,
                ["-m", options.WhisperModelPath, "-f", wav, "-oj", "-of", outBase, "-np"], TimeSpan.FromHours(2), ct);
            var json = outBase + ".json";
            if (wx != 0 || !File.Exists(json))
                return ExtractionResult.Fail(Name, "whisper.cpp failed: " + Truncate(werr));
            using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(json, ct));
            var segments = new List<ExtractedSegment>();
            if (doc.RootElement.TryGetProperty("transcription", out var arr))
            {
                // Group whisper segments into ~1 minute blocks with start timestamps.
                var sb = new StringBuilder();
                string? blockStart = null;
                var blockStartMs = 0L;
                foreach (var seg in arr.EnumerateArray())
                {
                    var text = seg.GetProperty("text").GetString()?.Trim() ?? "";
                    var from = seg.GetProperty("timestamps").GetProperty("from").GetString() ?? "";
                    var fromMs = seg.TryGetProperty("offsets", out var off) ? off.GetProperty("from").GetInt64() : 0;
                    if (text.Length == 0) continue;
                    blockStart ??= from;
                    if (sb.Length == 0) blockStartMs = fromMs;
                    sb.Append(text).Append(' ');
                    if (fromMs - blockStartMs >= 60_000)
                    {
                        segments.Add(new ExtractedSegment(sb.ToString().Trim(), "Transcript " + blockStart, null, null, blockStart));
                        sb.Clear();
                        blockStart = null;
                    }
                }
                if (sb.Length > 0) segments.Add(new ExtractedSegment(sb.ToString().Trim(), "Transcript " + blockStart, null, null, blockStart));
            }
            var total = segments.Sum(s => s.Text.Length);
            if (total < options.MinExtractedChars)
                return ExtractionResult.Fail(Name, "Transcription produced no speech text.") with { Metadata = new Dictionary<string, string> { ["speaker_segmentation"] = "not supported by whisper.cpp base" } };
            return new ExtractionResult
            {
                Success = true, Extractor = Name, Segments = segments, MediaStatus = MediaStatus.Processed,
                Metadata = new Dictionary<string, string> { ["model"] = Path.GetFileName(options.WhisperModelPath), ["speaker_segmentation"] = "not available" }
            };
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { /* temp cleanup best effort */ }
        }
    }

    private static string Truncate(string s) => s.Length > 500 ? s[..500] : s;
}

public sealed class AudioExtractor(ITranscriber transcriber) : IExtractor
{
    public string Name => "audio:" + transcriber.Name;
    public IReadOnlyCollection<string> Extensions => [".mp3", ".wav", ".m4a", ".ogg", ".flac", ".aac", ".wma", ".opus"];
    public SourceKind Kind => SourceKind.Audio;
    public Task<ExtractionResult> ExtractAsync(string path, CancellationToken ct) => transcriber.TranscribeAsync(path, ct);
}

/// <summary>Video: audio transcription plus OCR of a bounded set of sampled frames (not every frame; SRS 6.4).</summary>
public sealed class VideoExtractor(ITranscriber transcriber, IImageToText imageToText, MediaOptions options, string tempRoot) : IExtractor
{
    public string Name => "video:" + transcriber.Name + "+frames";
    public IReadOnlyCollection<string> Extensions => [".mp4", ".mkv", ".mov", ".avi", ".webm", ".wmv", ".m4v"];
    public SourceKind Kind => SourceKind.Video;

    public async Task<ExtractionResult> ExtractAsync(string path, CancellationToken ct)
    {
        if (!File.Exists(options.FfmpegPath))
            return ExtractionResult.Fail(Name, "ffmpeg is not configured; video is referenced only.", MediaStatus.Unavailable);
        var audio = await transcriber.TranscribeAsync(path, ct);
        var segments = new List<ExtractedSegment>(audio.Success ? audio.Segments : []);
        var meta = new Dictionary<string, string>(audio.Metadata) { ["audio"] = audio.Success ? "transcribed" : "failed: " + audio.Error };

        var work = Path.Combine(tempRoot, "frames-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            var (fx, _, ferr) = await ProcessRunner.RunAsync(options.FfmpegPath,
                ["-hide_banner", "-loglevel", "error", "-y", "-i", path, "-vf", $"fps=1/{Math.Max(1, options.VideoFrameIntervalSeconds)}",
                 "-frames:v", options.MaxVideoFrames.ToString(), Path.Combine(work, "frame_%03d.png")], TimeSpan.FromMinutes(20), ct);
            var frames = Directory.GetFiles(work, "frame_*.png").OrderBy(f => f).ToList();
            meta["frames_sampled"] = frames.Count.ToString();
            var seen = new HashSet<string>();
            for (var i = 0; i < frames.Count; i++)
            {
                var r = await imageToText.ExtractAsync(frames[i], ct);
                if (!r.Success) continue;
                var text = r.FullText.Trim();
                if (!seen.Add(Mindora.Core.Text.Fingerprints.ContentFingerprint(text))) continue; // identical slide text
                var ts = TimeSpan.FromSeconds(i * options.VideoFrameIntervalSeconds).ToString(@"hh\:mm\:ss");
                segments.Add(new ExtractedSegment(text, $"Frame text {ts}", null, null, ts));
            }
            if (fx != 0) meta["frames_error"] = ferr.Length > 300 ? ferr[..300] : ferr;
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { /* best effort */ }
        }
        if (segments.Count == 0)
            return ExtractionResult.Fail(Name, "Neither audio transcription nor frame OCR produced text. " + audio.Error) with { Metadata = meta };
        return new ExtractionResult { Success = true, Extractor = Name, Segments = segments, Metadata = meta, MediaStatus = MediaStatus.Processed };
    }
}

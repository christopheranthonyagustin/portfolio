using Mindora.Core.Model;
using Mindora.Core.Options;
using Mindora.Infrastructure.Extraction;

namespace Mindora.Tests.Integration;

/// <summary>Runs whisper.cpp, ffmpeg and Windows OCR for real when they are installed under %LOCALAPPDATA%\Mindora\tools; skipped otherwise.</summary>
public class RealMediaTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mindora-realmedia-").FullName;
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private static readonly string Tools = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mindora", "tools");
    private static MediaOptions Options => new()
    {
        FfmpegPath = Path.Combine(Tools, "ffmpeg", "ffmpeg.exe"),
        WhisperPath = Path.Combine(Tools, "whisper", "whisper-cli.exe"),
        WhisperModelPath = Path.Combine(Tools, "whisper", "ggml-base.en.bin"),
        VideoFrameIntervalSeconds = 2,
    };
    private static string Speech => Path.Combine(AppContext.BaseDirectory, "Fixtures", "synthetic-speech.wav");

    [SkippableFact]
    public async Task Whisper_transcribes_speech_with_timestamps()
    {
        var t = new WhisperCppTranscriber(Options, _dir);
        Skip.IfNot(t.IsAvailable, "whisper.cpp/ffmpeg not installed in the Mindora tools folder.");
        var r = await t.TranscribeAsync(Speech, default);
        Assert.True(r.Success, r.Error);
        Assert.Equal(MediaStatus.Processed, r.MediaStatus);
        Assert.Contains("backs up", r.FullText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("loopback", r.FullText, StringComparison.OrdinalIgnoreCase);
        Assert.All(r.Segments, s => Assert.False(string.IsNullOrEmpty(s.Timestamp)));
    }

    [SkippableFact]
    public async Task Video_yields_transcript_and_on_screen_text()
    {
        var o = Options;
        var t = new WhisperCppTranscriber(o, _dir);
        var ocr = new WindowsOcrImageToText(o);
        Skip.IfNot(t.IsAvailable && await ocr.IsAvailableAsync(default), "Media tools or Windows OCR not available.");
        var img = DocFixtures.TextImage(_dir, "Quarterly roadmap slide 2026");
        var video = Path.Combine(_dir, "clip.mp4");
        var (code, _, err) = await ProcessRunner.RunAsync(o.FfmpegPath,
            ["-y", "-loop", "1", "-i", img, "-i", Speech, "-c:v", "libopenh264", "-pix_fmt", "yuv420p", "-vf", "scale=1400:220", "-c:a", "aac", "-shortest", video],
            TimeSpan.FromMinutes(2), default);
        if (code != 0)
            (code, _, err) = await ProcessRunner.RunAsync(o.FfmpegPath,
                ["-y", "-loop", "1", "-i", img, "-i", Speech, "-c:v", "mpeg4", "-q:v", "2", "-c:a", "aac", "-shortest", video],
                TimeSpan.FromMinutes(2), default);
        Assert.True(code == 0, err);
        var r = await new VideoExtractor(t, ocr, o, _dir).ExtractAsync(video, default);
        Assert.True(r.Success, r.Error);
        Assert.Contains("loopback", r.FullText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("roadmap", r.FullText, StringComparison.OrdinalIgnoreCase);
    }

    [SkippableFact]
    public async Task Corrupt_audio_fails_honestly()
    {
        var t = new WhisperCppTranscriber(Options, _dir);
        Skip.IfNot(t.IsAvailable, "whisper.cpp/ffmpeg not installed.");
        var bad = Path.Combine(_dir, "bad.mp3");
        File.WriteAllText(bad, "not audio");
        var r = await t.TranscribeAsync(bad, default);
        Assert.False(r.Success);
        Assert.NotEqual(MediaStatus.Processed, r.MediaStatus);
    }
}

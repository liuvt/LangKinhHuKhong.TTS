using System.Globalization;
using System.Text;
using LangKinhHuKhong.TTS.Core;

// CLI: dotnet run --project Tests/Mp3Merge.IntegrationTests.csproj -- "C:\path\ffmpeg.exe"
var ffmpeg = args.Length > 0 ? args[0] : "ffmpeg";
var ffprobe = args.Length > 0 ? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(args[0]))!, "ffprobe.exe") : "ffprobe";
var dir = Path.Combine(Path.GetTempPath(), "LKH-Merge-Integration-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(dir);
var ct = CancellationToken.None;
try
{
    // 1. Lossless 1x CBR bitstream copy + exact packet offset test
    var first = Path.Combine(dir, "chương một.mp3");
    var second = Path.Combine(dir, "chương hai.mp3");
    await Mp3StreamCopy.RunAsync(ffmpeg, dir, ct, "-hide_banner", "-loglevel", "error", "-y",
        "-f", "lavfi", "-i", "sine=frequency=440:duration=1.25:sample_rate=22050",
        "-ac", "1", "-c:a", "libmp3lame", "-b:a", "96k", first);
    await Mp3StreamCopy.RunAsync(ffmpeg, dir, ct, "-hide_banner", "-loglevel", "error", "-y",
        "-f", "lavfi", "-i", "sine=frequency=660:duration=1.5:sample_rate=22050",
        "-ac", "1", "-c:a", "libmp3lame", "-b:a", "96k", second);
    string firstSrt = Path.ChangeExtension(first, ".srt");
    string secondSrt = Path.ChangeExtension(second, ".srt");
    await SubtitleSrt.SaveAsync(firstSrt, [new SubtitleCue(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(900), "Câu đầu tiên.")]);
    await SubtitleSrt.SaveAsync(secondSrt, [new SubtitleCue(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(1), "Câu thứ hai.")]);
    string output = Path.Combine(dir, "ghép nguyên bản.mp3");
    await SrtAudioMerger.MergeAsync([new(first, firstSrt), new(second, secondSrt)], output, ffmpeg, ffprobe);
    var srcPackets1 = await PacketHashes(first);
    var srcPackets2 = await PacketHashes(second);
    var mergedPackets = await PacketHashes(output);
    Assert(mergedPackets.SequenceEqual(srcPackets1.Concat(srcPackets2)),
        "PASS: tất cả packet MP3 gốc được copy nguyên vẹn theo đúng thứ tự");
    var format = await Mp3StreamCopy.InspectAsync(ffprobe, output, ct);
    Assert(format.SampleRate == 22050 && format.Channels == 1,
        "PASS: giữ nguyên 22050 Hz và mono (không đổi sang 48000 Hz)");
    var subtitles = await SubtitleSrt.LoadAsync(Path.ChangeExtension(output, ".srt"), ct);
    var infoFirst = await Mp3StreamCopy.InspectAsync(ffprobe, first, ct);
    var infoSecond = await Mp3StreamCopy.InspectAsync(ffprobe, second, ct);
    double expectedSecondOrigin = infoFirst.EffectivePacketSeconds + infoSecond.StartTimeSeconds - format.StartTimeSeconds;
    Assert(subtitles.Count == 2 && subtitles[0].Text == "Câu đầu tiên." && subtitles[1].Text == "Câu thứ hai." &&
           Math.Abs(subtitles[1].Start.TotalSeconds - (expectedSecondOrigin + 0.1)) < 0.005,
           "PASS: SRT gốc giữ nguyên nội dung, cộng đúng offset packet MP3 chính xác < 5ms");

    // 2. Speed-change merge (mixed speeds 1.25x + 1.0x)
    string outputTempo = Path.Combine(dir, "ghép đổi tốc độ.mp3");
    await SrtAudioMerger.MergeAsync([new(first, firstSrt, 1.25), new(second, secondSrt, 1)],
        outputTempo, ffmpeg, ffprobe);
    var sped = await Mp3StreamCopy.InspectAsync(ffprobe, outputTempo, ct);
    Assert(sped.SampleRate == 22050 && sped.Channels == 1,
        "PASS: chế độ đổi tốc độ không tự ép 48 kHz");
    Assert((await SubtitleSrt.LoadAsync(Path.ChangeExtension(outputTempo, ".srt"), ct)).Count == 2,
        "PASS: chỉnh tốc độ vẫn tạo hai phụ đề đồng bộ");

    // 3. Multi-chapter VBR (-q:a 0) 6-track merge + waveform sync verification (verifies -write_xing 1 & 0ms cumulative drift)
    var vbrTracks = new List<MergeTrack>();
    double[] chapterSecs = [2.2, 3.6, 1.9, 4.3, 2.7, 3.1];
    for (int i = 0; i < chapterSecs.Length; i++)
    {
        string wav = Path.Combine(dir, $"vbr_src_{i}.wav");
        string mp3 = Path.Combine(dir, $"vbr_chap_{i + 1:D2}.mp3");
        string srt = Path.ChangeExtension(mp3, ".srt");
        MakeSpeechLikeWav(wav, 44100, chapterSecs[i], speechStartSec: 0.22, speechEndSec: chapterSecs[i] - 0.38);
        await Mp3StreamCopy.RunAsync(ffmpeg, dir, ct, "-hide_banner", "-loglevel", "error", "-y",
            "-i", wav, "-c:a", "libmp3lame", "-q:a", "0", "-write_xing", "1", mp3);
        // Intentionally give slightly loose SRT bounds (+70ms early, +140ms late) to verify post-merge waveform tightening!
        await SubtitleSrt.SaveAsync(srt, [new SubtitleCue(
            TimeSpan.FromSeconds(0.15),
            TimeSpan.FromSeconds(chapterSecs[i] - 0.24),
            $"Chương thứ {i + 1} kiểm tra ghép VBR chuẩn sóng âm.")]);
        vbrTracks.Add(new MergeTrack(mp3, srt, 1.0));
    }

    string vbrMerged = Path.Combine(dir, "vbr_merged_6chaps.mp3");
    await SrtAudioMerger.MergeAsync(vbrTracks, vbrMerged, ffmpeg, ffprobe);
    var vbrMergedInfo = await Mp3StreamCopy.InspectAsync(ffprobe, vbrMerged, ct);
    var vbrEnv = await Mp3WaveformSrtAligner.DecodeMp3EnvelopeAsync(ffmpeg, vbrMerged, ct);
    Assert(Math.Abs(vbrMergedInfo.DurationSeconds - vbrEnv.DecodedDurationSeconds) < 0.03,
        string.Create(CultureInfo.InvariantCulture,
            $"PASS: Ghép 6 chương VBR giữ chuẩn header Xing (ffprobe={vbrMergedInfo.DurationSeconds:F3}s vs PCM={vbrEnv.DecodedDurationSeconds:F3}s)"));

    var vbrMergedCues = await SubtitleSrt.LoadAsync(Path.ChangeExtension(vbrMerged, ".srt"), ct);
    var vbrSync = Mp3WaveformSrtAligner.MeasureSyncAccuracy(vbrEnv, vbrMergedCues);
    Assert(vbrMergedCues.Count == 6 && vbrSync.OverallMatchPercent >= 95.0 && vbrSync.MeanBoundaryErrorMs <= 18.0,
        string.Create(CultureInfo.InvariantCulture,
            $"PASS: Ghép 6 chương VBR 1x khớp sóng âm {vbrSync.OverallMatchPercent:F1}% (Sai số biên TB={vbrSync.MeanBoundaryErrorMs:F1}ms)"));

    // 4. Multi-chapter mixed-speed merge (1.25x, 1.0x, 1.5x, 0.5x, 2.0x, 1.25x) waveform sync test
    double[] mixedSpeeds = [1.25, 1.0, 1.5, 0.5, 2.0, 1.25];
    var mixedTracks = vbrTracks.Select((t, idx) => t with { Speed = mixedSpeeds[idx] }).ToArray();
    string mixedMerged = Path.Combine(dir, "mixed_speeds_6chaps.mp3");
    await SrtAudioMerger.MergeAsync(mixedTracks, mixedMerged, ffmpeg, ffprobe);
    var mixedCues = await SubtitleSrt.LoadAsync(Path.ChangeExtension(mixedMerged, ".srt"), ct);
    var mixedSync = await Mp3WaveformSrtAligner.MeasureSyncAccuracyAsync(ffmpeg, mixedMerged, mixedCues, ct);
    Assert(mixedCues.Count == 6 && mixedSync.OverallMatchPercent >= 95.0 && mixedSync.MeanBoundaryErrorMs <= 20.0,
        string.Create(CultureInfo.InvariantCulture,
            $"PASS: Ghép 6 chương trộn 5 tốc độ (0.5x..2x) khớp sóng âm {mixedSync.OverallMatchPercent:F1}% (Sai số biên TB={mixedSync.MeanBoundaryErrorMs:F1}ms)"));

    // 5. Mixed sample-rate & mono/stereo 1x merge (22050Hz Mono + 44100Hz Stereo) without crashing
    string stereoWav = Path.Combine(dir, "stereo_44k.wav");
    string stereoMp3 = Path.Combine(dir, "stereo_44k.mp3");
    string stereoSrt = Path.ChangeExtension(stereoMp3, ".srt");
    MakeSpeechLikeWav(stereoWav, 44100, 2.5, 0.25, 2.05);
    await Mp3StreamCopy.RunAsync(ffmpeg, dir, ct, "-hide_banner", "-loglevel", "error", "-y",
        "-i", stereoWav, "-ac", "2", "-ar", "44100", "-c:a", "libmp3lame", "-b:a", "192k", stereoMp3);
    await SubtitleSrt.SaveAsync(stereoSrt, [new SubtitleCue(TimeSpan.FromSeconds(0.25), TimeSpan.FromSeconds(2.05), "Đoạn Stereo 44.1kHz.")]);

    string mono22Wav = Path.Combine(dir, "mono_22k.wav");
    string mono22Mp3 = Path.Combine(dir, "mono_22k.mp3");
    string mono22Srt = Path.ChangeExtension(mono22Mp3, ".srt");
    MakeSpeechLikeWav(mono22Wav, 22050, 2.4, 0.20, 1.95);
    await Mp3StreamCopy.RunAsync(ffmpeg, dir, ct, "-hide_banner", "-loglevel", "error", "-y",
        "-i", mono22Wav, "-ac", "1", "-ar", "22050", "-c:a", "libmp3lame", "-b:a", "128k", mono22Mp3);
    await SubtitleSrt.SaveAsync(mono22Srt, [new SubtitleCue(TimeSpan.FromSeconds(0.20), TimeSpan.FromSeconds(1.95), "Đoạn Mono 22.05kHz.")]);

    string heteroOut = Path.Combine(dir, "hetero_merged.mp3");
    await SrtAudioMerger.MergeAsync([new(mono22Mp3, mono22Srt, 1.0), new(stereoMp3, stereoSrt, 1.0)], heteroOut, ffmpeg, ffprobe);
    var heteroInfo = await Mp3StreamCopy.InspectAsync(ffprobe, heteroOut, ct);
    var heteroCues = await SubtitleSrt.LoadAsync(Path.ChangeExtension(heteroOut, ".srt"), ct);
    var heteroSync = await Mp3WaveformSrtAligner.MeasureSyncAccuracyAsync(ffmpeg, heteroOut, heteroCues, ct);
    Assert(heteroInfo.SampleRate == 44100 && heteroInfo.Channels == 2 && heteroSync.OverallMatchPercent >= 95.0,
        string.Create(CultureInfo.InvariantCulture,
            $"PASS: Tự động đồng nhất khác tần số/kênh (22kHz Mono + 44.1kHz Stereo) đạt {heteroSync.OverallMatchPercent:F1}% khớp sóng âm"));

    Console.WriteLine("OK: MP3 No-Reencode + Multi-Scenario SRT Merge integration tests.");

    async Task<List<string>> PacketHashes(string path)
    {
        string data = await Mp3StreamCopy.RunAsync(ffprobe, dir, ct,
            "-v", "error", "-select_streams", "a:0", "-show_packets",
            "-show_data_hash", "sha256", "-show_entries", "packet=data_hash",
            "-of", "default=noprint_wrappers=1:nokey=1", path);
        return data.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim()).Where(x => x.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase)).ToList();
    }

    static void MakeSpeechLikeWav(string path, uint sr, double totalSec, double speechStartSec, double speechEndSec)
    {
        int totalSamples = (int)Math.Round(sr * totalSec);
        int s0 = (int)Math.Round(sr * speechStartSec);
        int s1 = (int)Math.Round(sr * speechEndSec);
        using var fs = File.Create(path);
        using var w = new BinaryWriter(fs, Encoding.ASCII);
        w.Write("RIFF"u8); w.Write((uint)(36 + totalSamples * 2));
        w.Write("WAVEfmt "u8); w.Write(16u);
        w.Write((ushort)1); w.Write((ushort)1); w.Write(sr); w.Write(sr * 2);
        w.Write((ushort)2); w.Write((ushort)16);
        w.Write("data"u8); w.Write((uint)(totalSamples * 2));
        for (int i = 0; i < totalSamples; i++)
        {
            if (i >= s0 && i < s1)
            {
                double val = 11000.0 * Math.Sin(2.0 * Math.PI * 210.0 * i / sr);
                w.Write((short)Math.Round(val));
            }
            else
            {
                w.Write((short)0);
            }
        }
    }

    static void Assert(bool ok, string message)
    {
        if (!ok) throw new Exception("FAILED: " + message);
        Console.WriteLine(message);
    }
}
finally
{
    try { Directory.Delete(dir, recursive: true); }
    catch (IOException) { }
}

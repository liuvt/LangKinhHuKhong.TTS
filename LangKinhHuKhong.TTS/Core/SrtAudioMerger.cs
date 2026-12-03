using System.Globalization;
using System.Text;

namespace LangKinhHuKhong.TTS.Core;

public sealed record MergeTrack(string Mp3Path, string SrtPath, double Speed = 1.0);
public sealed record MergeProgress(int Completed, int Total, string Message);

/// <summary>
/// Synchronized MP3 + SRT merger:
/// - Compatible 1x tracks: lossless MPEG packet stream-copy (-c:a copy -write_xing 1) with universal packet-clock
///   compensation (runningPacketSec + trackStartTime - mergedStartTime => &lt;1ms drift across CBR, VBR, and 100+ chapters)
///   plus track-bounded MP3 waveform refinement.
/// - Speed changes (0.5x..2.0x) or mixed sample-rate/channel inputs: decode to uniform 16-bit lossless FLAC segments,
///   measure exact PCM sample counts (duration_ts / sample_rate), encode once at LAME VBR -q:a 0 -write_xing 1,
///   and lock SRT boundaries directly onto the encoded MP3 waveform within strict per-track corridors.
/// </summary>
public static class SrtAudioMerger
{
    private static readonly double[] Allowed = { 0.5, 1.0, 1.25, 1.5, 2.0 };

    public static async Task MergeAsync(IReadOnlyList<MergeTrack> tracks, string outputMp3,
        string ffmpegPath = "ffmpeg", string ffprobePath = "ffprobe",
        IProgress<MergeProgress>? progress = null, CancellationToken ct = default)
    {
        if (tracks.Count == 0) throw new ArgumentException("Cần chọn ít nhất một MP3.");
        if (!outputMp3.EndsWith(".mp3", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Đầu ra phải là .mp3.");
        string destMp3 = Path.GetFullPath(outputMp3);
        string destSrt = Path.ChangeExtension(destMp3, ".srt");
        if (File.Exists(destMp3) || File.Exists(destSrt))
            throw new IOException("File đầu ra đã tồn tại, hãy chọn tên khác.");
        if (tracks.Any(x => !Allowed.Any(a => Math.Abs(x.Speed - a) < 0.00001)))
            throw new ArgumentOutOfRangeException(nameof(tracks), "Tốc độ hỗ trợ: 0.5, 1, 1.25, 1.5, 2.");
        foreach (var track in tracks)
        {
            if (!File.Exists(track.Mp3Path)) throw new FileNotFoundException("Không tìm thấy MP3.", track.Mp3Path);
            if (!File.Exists(track.SrtPath)) throw new FileNotFoundException("Không tìm thấy SRT gốc.", track.SrtPath);
            if (string.Equals(Path.GetFullPath(track.Mp3Path), destMp3, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Không được ghi đè MP3 đầu vào.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(destMp3)!);
        string work = Path.Combine(Path.GetTempPath(), "LKH-SRTMerge-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        bool outputWasCopied = false;
        try
        {
            int n = tracks.Count;
            var info = new Mp3StreamCopy.Mp3Info[n];
            await Parallel.ForEachAsync(
                Enumerable.Range(0, n),
                new ParallelOptions { MaxDegreeOfParallelism = Math.Max(4, Environment.ProcessorCount), CancellationToken = ct },
                async (idx, token) => info[idx] = await Mp3StreamCopy.InspectAsync(ffprobePath, tracks[idx].Mp3Path, token));

            int targetRate = info.Max(x => x.SampleRate);
            int targetChannels = info.Max(x => x.Channels);
            bool formatMismatch = info.Any(x => x.SampleRate != targetRate || x.Channels != targetChannels);
            bool allNativeSpeed = tracks.All(t => Math.Abs(t.Speed - 1.0) < 1e-10);
            bool directCopy = allNativeSpeed && !formatMismatch;

            // Load and validate all source SRT files up-front before audio processing
            var loadedCues = new List<SubtitleCue>[n];
            for (int i = 0; i < n; i++)
            {
                ct.ThrowIfCancellationRequested();
                var cues = await SubtitleSrt.LoadAsync(tracks[i].SrtPath, ct);
                if (cues.Count == 0)
                    throw new InvalidDataException("SRT không có phụ đề: " + tracks[i].SrtPath);

                double maxValidSec = Math.Max(info[i].DurationSeconds, info[i].EffectivePacketSeconds) + 1.5;
                if (cues[0].Start.TotalSeconds > maxValidSec || cues.Any(c => c.Start.TotalSeconds > maxValidSec))
                    throw new InvalidDataException("Phụ đề SRT vượt quá thời lượng MP3: " + tracks[i].SrtPath);

                loadedCues[i] = cues;
            }

            string temporaryMp3 = Path.Combine(work, "merged.mp3");
            var boundedSubtitles = new List<Mp3WaveformSrtAligner.TrackBoundedCue>(loadedCues.Sum(x => x.Count));
            List<SubtitleCue> finalSubtitles;

            if (directCopy)
            {
                progress?.Report(new MergeProgress(1, n + 2, "Ghép MP3 nguyên bản 1× (-c:a copy -write_xing 1)..."));
                await Mp3StreamCopy.ConcatenateAsync(
                    ffmpegPath,
                    ffprobePath,
                    tracks.Select(t => t.Mp3Path).ToArray(),
                    temporaryMp3,
                    work,
                    ct,
                    info,
                    writeXingHeader: true);

                var mergedInfo = await Mp3StreamCopy.InspectAsync(ffprobePath, temporaryMp3, ct);
                double mergedMaxSec = Math.Max(mergedInfo.DurationSeconds, mergedInfo.EffectivePacketSeconds - mergedInfo.StartTimeSeconds);

                // Universal exact MPEG packet offset equation:
                // Packet 0 of track i sits at runningPacketSec; sample 0 of track i sits at +info[i].StartTimeSeconds;
                // decoded merged MP3 trims mergedInfo.StartTimeSeconds at the beginning => <1ms accuracy across CBR & VBR!
                double runningPacketSec = 0.0;
                for (int i = 0; i < n; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    progress?.Report(new MergeProgress(i + 1, n + 2, $"Đồng bộ khung gói tin SRT chương {i + 1}/{n}..."));

                    double trackCueOrigin = runningPacketSec + info[i].StartTimeSeconds - mergedInfo.StartTimeSeconds;
                    double trackBoundLo = Math.Clamp(runningPacketSec - mergedInfo.StartTimeSeconds, 0.0, mergedMaxSec);
                    double trackBoundHi = Math.Clamp(runningPacketSec + info[i].EffectivePacketSeconds - mergedInfo.StartTimeSeconds, trackBoundLo, mergedMaxSec);
                    double srcCap = Math.Max(info[i].DurationSeconds, info[i].EffectivePacketSeconds);

                    foreach (var cue in loadedCues[i])
                    {
                        double start = Math.Clamp(cue.Start.TotalSeconds, 0.0, srcCap);
                        double end = Math.Clamp(cue.End.TotalSeconds, start, srcCap);
                        if (end <= start) continue;

                        double mappedStart = Math.Clamp(trackCueOrigin + start, trackBoundLo, mergedMaxSec);
                        double mappedEnd = Math.Clamp(trackCueOrigin + end, mappedStart, mergedMaxSec);
                        if (boundedSubtitles.Count > 0 && mappedStart < boundedSubtitles[^1].End.TotalSeconds)
                            mappedStart = boundedSubtitles[^1].End.TotalSeconds;
                        if (mappedEnd > mappedStart)
                        {
                            boundedSubtitles.Add(new Mp3WaveformSrtAligner.TrackBoundedCue(
                                TimeSpan.FromSeconds(mappedStart),
                                TimeSpan.FromSeconds(mappedEnd),
                                cue.Text,
                                i,
                                trackBoundLo,
                                Math.Max(trackBoundHi, mappedEnd)));
                        }
                    }

                    runningPacketSec += info[i].EffectivePacketSeconds;
                }

                // Perform track-bounded MP3 waveform lock for merges up to 4 hours so even older/external SRTs
                // with untrimmed silence snap cleanly to the merged MP3 speech envelope (flat test tones stay untouched).
                if (mergedInfo.DurationSeconds <= 4 * 3600.0)
                {
                    progress?.Report(new MergeProgress(n + 1, n + 2, "Khóa vi chỉnh mốc SRT theo sóng âm MP3 đã ghép..."));
                    finalSubtitles = await Mp3WaveformSrtAligner.RefineMergedCuesAgainstMp3Async(
                        ffmpegPath, temporaryMp3, boundedSubtitles, ct);
                }
                else
                {
                    finalSubtitles = boundedSubtitles
                        .Select(c => new SubtitleCue(c.Start, c.End, c.Text))
                        .ToList();
                }
            }
            else
            {
                var pcmParts = new string[n];
                var exactFlacDurations = new double[n];

                for (int i = 0; i < n; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var track = tracks[i];
                    progress?.Report(new MergeProgress(i, n + 2,
                        allNativeSpeed
                            ? $"Đồng nhất chuẩn âm thanh {i + 1}/{n} ({targetRate} Hz)..."
                            : $"Xử lý tốc độ {track.Speed:0.##}× đoạn {i + 1}/{n} (FLAC lossless)..."));

                    string part = Path.Combine(work, $"audio-{i + 1:D5}.flac");
                    var args = new List<string>
                    {
                        "-hide_banner", "-loglevel", "error", "-nostdin", "-y",
                        "-i", track.Mp3Path, "-map", "0:a:0", "-vn", "-sn", "-dn"
                    };
                    if (Math.Abs(track.Speed - 1.0) > 1e-10)
                        args.AddRange(["-af", BuildAtempoFilter(track.Speed)]);

                    // Force uniform s16 sample format, sample rate, and channel layout across all FLAC segments
                    // so FFmpeg concat demuxer never encounters mid-stream s32/s16 block-size switches.
                    args.AddRange([
                        "-ar", targetRate.ToString(CultureInfo.InvariantCulture),
                        "-ac", targetChannels.ToString(CultureInfo.InvariantCulture),
                        "-sample_fmt", "s16",
                        "-c:a", "flac",
                        part
                    ]);

                    await Mp3StreamCopy.RunAsync(ffmpegPath, work, ct, args.ToArray());
                    exactFlacDurations[i] = await ProbeExactSampleDurationAsync(ffprobePath, part, targetRate, ct);
                    pcmParts[i] = part;
                }

                double runningOffset = 0.0;
                for (int i = 0; i < n; i++)
                {
                    double durationBefore = info[i].DurationSeconds;
                    double durationAfter = exactFlacDurations[i];
                    double ratio = durationBefore > 0 ? (durationAfter / durationBefore) : (1.0 / tracks[i].Speed);
                    double trackStart = runningOffset;
                    double trackEnd = runningOffset + durationAfter;
                    double srcCap = Math.Max(durationBefore, info[i].EffectivePacketSeconds);

                    foreach (var cue in loadedCues[i])
                    {
                        double start = Math.Clamp(cue.Start.TotalSeconds, 0.0, srcCap);
                        double end = Math.Clamp(cue.End.TotalSeconds, start, srcCap);
                        if (end <= start) continue;

                        double mappedStart = trackStart + start * ratio;
                        double mappedEnd = Math.Min(trackEnd + 0.05, trackStart + end * ratio);
                        if (boundedSubtitles.Count > 0 && mappedStart < boundedSubtitles[^1].End.TotalSeconds)
                            mappedStart = boundedSubtitles[^1].End.TotalSeconds;
                        if (mappedEnd > mappedStart)
                        {
                            boundedSubtitles.Add(new Mp3WaveformSrtAligner.TrackBoundedCue(
                                TimeSpan.FromSeconds(mappedStart),
                                TimeSpan.FromSeconds(mappedEnd),
                                cue.Text,
                                i,
                                trackStart,
                                Math.Max(trackEnd, mappedEnd)));
                        }
                    }

                    runningOffset += durationAfter;
                }

                progress?.Report(new MergeProgress(n, n + 2,
                    "Xuất MP3 chất lượng cao (LAME VBR -q:a 0 -write_xing 1, mã hóa một lần)..."));
                string concatFile = Path.Combine(work, "flac-list.ffconcat");
                var sb = new StringBuilder("ffconcat version 1.0\n");
                foreach (var p in pcmParts)
                    sb.Append(Mp3StreamCopy.MakeConcatEntry(p)).Append('\n');
                await File.WriteAllTextAsync(concatFile, sb.ToString(), new UTF8Encoding(false), ct);

                await Mp3StreamCopy.RunAsync(ffmpegPath, work, ct,
                    "-hide_banner", "-loglevel", "error", "-nostdin", "-y",
                    "-f", "concat", "-safe", "0", "-i", concatFile, "-map", "0:a:0", "-vn", "-sn", "-dn",
                    "-c:a", "libmp3lame", "-q:a", "0", "-write_xing", "1", temporaryMp3);

                progress?.Report(new MergeProgress(n + 1, n + 2, "Khóa mốc SRT trực tiếp lên sóng âm MP3 đã mã hóa..."));
                finalSubtitles = await Mp3WaveformSrtAligner.RefineMergedCuesAgainstMp3Async(
                    ffmpegPath, temporaryMp3, boundedSubtitles, ct);
            }

            ct.ThrowIfCancellationRequested();
            string temporarySrt = Path.Combine(work, "merged.srt");
            await SubtitleSrt.SaveAsync(temporarySrt, finalSubtitles, ct);
            ct.ThrowIfCancellationRequested();
            File.Copy(temporaryMp3, destMp3, overwrite: false);
            outputWasCopied = true;
            File.Copy(temporarySrt, destSrt, overwrite: false);
            outputWasCopied = false;
            progress?.Report(new MergeProgress(n + 2, n + 2, directCopy ?
                "Hoàn tất: ghép nguyên bản 1×, không nén lại, SRT khớp sóng âm MP3." :
                "Hoàn tất: chuẩn hóa tốc độ/định dạng, MP3 mã hóa một lần + SRT khớp sóng âm."));
        }
        catch
        {
            if (outputWasCopied && File.Exists(destMp3)) File.Delete(destMp3);
            throw;
        }
        finally
        {
            try { Directory.Delete(work, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<double> ProbeExactSampleDurationAsync(string ffprobe, string flacPath, int fallbackRate, CancellationToken ct)
    {
        string stdout = await Mp3StreamCopy.RunAsync(ffprobe, Path.GetDirectoryName(Path.GetFullPath(flacPath))!, ct,
            "-v", "error", "-select_streams", "a:0",
            "-show_entries", "stream=duration_ts,sample_rate:format=duration",
            "-of", "default=noprint_wrappers=1", flacPath);

        long durationTs = 0;
        int sampleRate = fallbackRate;
        double formatDuration = 0.0;

        foreach (var raw in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var kv = raw.Split('=', 2);
            if (kv.Length != 2) continue;
            string k = kv[0].Trim();
            string v = kv[1].Trim();
            if (k.Equals("duration_ts", StringComparison.OrdinalIgnoreCase))
                _ = long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out durationTs);
            else if (k.Equals("sample_rate", StringComparison.OrdinalIgnoreCase))
                _ = int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out sampleRate);
            else if (k.Equals("duration", StringComparison.OrdinalIgnoreCase))
                _ = double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out formatDuration);
        }

        if (durationTs > 0 && sampleRate > 0)
            return durationTs / (double)sampleRate;
        if (formatDuration > 0)
            return formatDuration;

        return await Mp3StreamCopy.ProbeDurationAsync(ffprobe, flacPath, ct);
    }

    private static string BuildAtempoFilter(double speed)
    {
        var filters = new List<string>();
        while (speed > 2.0 + 1e-10) { filters.Add("atempo=2"); speed /= 2.0; }
        while (speed < 0.5 - 1e-10) { filters.Add("atempo=0.5"); speed /= 0.5; }
        filters.Add("atempo=" + speed.ToString("0.########", CultureInfo.InvariantCulture));
        return string.Join(',', filters);
    }
}

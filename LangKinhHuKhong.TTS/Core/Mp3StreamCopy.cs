using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace LangKinhHuKhong.TTS.Core;

/// <summary>
/// Lossless-in-the-bitstream-sense MP3 concatenation: -c:a copy, no decode,
/// resample, channel remix, volume change or second MP3 encode.
/// Tracks exact MPEG audio packet counts (1152 samples/frame @ >=32kHz, 576 @ &lt;32kHz)
/// and LAME start_time so concatenated SRT offsets have 0.0ms cumulative drift.
/// </summary>
public static class Mp3StreamCopy
{
    public sealed record Mp3Info(
        int SampleRate,
        int Channels,
        double DurationSeconds,
        double StartTimeSeconds = 0.0,
        double PacketDurationSeconds = 0.0)
    {
        public double EffectivePacketSeconds => PacketDurationSeconds > 0 ? PacketDurationSeconds : DurationSeconds;
    }

    public static async Task<Mp3Info> InspectAsync(string ffprobe, string path, CancellationToken ct)
    {
        string stdout = await RunAsync(ffprobe, Path.GetDirectoryName(Path.GetFullPath(path))!, ct,
            "-v", "error", "-select_streams", "a:0", "-count_packets",
            "-show_entries", "stream=codec_name,sample_rate,channels,start_time,nb_read_packets,duration:format=duration",
            "-of", "default=noprint_wrappers=1", path);

        string? codec = null;
        int rate = 0;
        int channels = 0;
        double startTime = 0.0;
        long nbPackets = 0;
        double formatDuration = 0.0;
        double streamDuration = 0.0;

        foreach (var rawLine in stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var kv = rawLine.Split('=', 2);
            if (kv.Length != 2) continue;
            string key = kv[0].Trim();
            string val = kv[1].Trim();
            if (key.Equals("codec_name", StringComparison.OrdinalIgnoreCase))
                codec ??= val;
            else if (key.Equals("sample_rate", StringComparison.OrdinalIgnoreCase) && rate <= 0)
                _ = int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out rate);
            else if (key.Equals("channels", StringComparison.OrdinalIgnoreCase) && channels <= 0)
                _ = int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out channels);
            else if (key.Equals("start_time", StringComparison.OrdinalIgnoreCase))
            {
                if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double st) && double.IsFinite(st) && st >= 0)
                    startTime = st;
            }
            else if (key.Equals("nb_read_packets", StringComparison.OrdinalIgnoreCase))
                _ = long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out nbPackets);
            else if (key.Equals("duration", StringComparison.OrdinalIgnoreCase))
            {
                if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d) && d > 0)
                {
                    if (streamDuration <= 0) streamDuration = d;
                    else formatDuration = d;
                }
            }
        }

        if (codec != "mp3" || rate <= 0 || channels <= 0)
            throw new InvalidDataException("File đầu vào phải có audio MP3 hợp lệ: " + path);

        double duration = formatDuration > 0 ? formatDuration : streamDuration;
        double samplesPerFrame = rate >= 32000 ? 1152.0 : 576.0;
        double packetDuration = nbPackets > 0 ? (nbPackets * samplesPerFrame / rate) : duration;
        // Guard against VBR MP3s with missing/corrupted Xing headers where format=duration is estimated from first frame bitrate:
        if (packetDuration > 0 && (duration <= 0 || Math.Abs(duration - packetDuration) > 0.25))
            duration = Math.Max(0.01, packetDuration - startTime);
        if (duration <= 0)
            throw new InvalidDataException("Không xác định được thời lượng MP3: " + path);

        return new Mp3Info(rate, channels, duration, startTime, packetDuration);
    }

    public static void EnsureCompatible(IReadOnlyList<Mp3Info> infos)
    {
        if (infos.Count == 0) throw new ArgumentException("Không có MP3 cần ghép.");
        var first = infos[0];
        if (infos.Any(x => x.SampleRate != first.SampleRate || x.Channels != first.Channels))
            throw new InvalidOperationException(
                "Ghép nguyên bản không nén yêu cầu MP3 cùng sample rate và số kênh. " +
                "Các file hiện không cùng thông số; không tự mã hóa lại để tránh nhòe giọng. " +
                "Hãy tạo các đoạn cùng model/cấu hình, hoặc chuẩn hóa nguồn có chủ đích trước khi ghép.");
    }

    public static string MakeConcatEntry(string path)
    {
        // FFmpeg concat demuxer uses single quotes; portable '/' avoids backslash escaping on Windows.
        string normalized = Path.GetFullPath(path).Replace('\\', '/');
        return "file '" + normalized.Replace("'", "'\\''") + "'";
    }

    public static async Task ConcatenateAsync(string ffmpeg, string ffprobe, IReadOnlyList<string> sources,
        string outputMp3, string workDir, CancellationToken ct,
        IReadOnlyList<Mp3Info>? alreadyInspected = null,
        bool writeXingHeader = true)
    {
        if (sources.Count == 0) throw new ArgumentException("Không có MP3 cần ghép.");
        IReadOnlyList<Mp3Info> checkedInfo;
        if (alreadyInspected is not null)
        {
            checkedInfo = alreadyInspected;
        }
        else
        {
            var inspected = new Mp3Info[sources.Count];
            await Parallel.ForEachAsync(
                Enumerable.Range(0, sources.Count),
                new ParallelOptions { MaxDegreeOfParallelism = Math.Max(4, Environment.ProcessorCount), CancellationToken = ct },
                async (idx, token) => inspected[idx] = await InspectAsync(ffprobe, sources[idx], token));
            checkedInfo = inspected;
        }
        EnsureCompatible(checkedInfo);
        foreach (var file in sources)
            if (!File.Exists(file)) throw new FileNotFoundException("Không tìm thấy MP3 đầu vào.", file);
        if (sources.Any(s => string.Equals(Path.GetFullPath(s), Path.GetFullPath(outputMp3),
                StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Không được ghi đè file MP3 nguồn.");
        Directory.CreateDirectory(workDir);
        string concatFile = Path.Combine(workDir, "mp3-copy-" + Guid.NewGuid().ToString("N") + ".ffconcat");
        try
        {
            var sb = new StringBuilder("ffconcat version 1.0\n");
            foreach (var src in sources)
                sb.Append(MakeConcatEntry(src)).Append('\n');
            await File.WriteAllTextAsync(concatFile, sb.ToString(),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct);

            var args = new List<string>
            {
                "-hide_banner", "-loglevel", "error", "-nostdin", "-y",
                "-f", "concat", "-safe", "0", "-i", concatFile,
                "-map", "0:a:0", "-vn", "-sn", "-dn", "-c:a", "copy"
            };
            if (writeXingHeader)
            {
                args.Add("-write_xing");
                args.Add("1");
            }
            args.Add(outputMp3);

            await RunAsync(ffmpeg, workDir, ct, args.ToArray());
            if (!File.Exists(outputMp3) || new FileInfo(outputMp3).Length == 0)
                throw new IOException("FFmpeg không tạo được MP3 ghép (stream copy).");
        }
        finally { if (File.Exists(concatFile)) File.Delete(concatFile); }
    }

    public static async Task<double> ProbeDurationAsync(string ffprobe, string path, CancellationToken ct)
    {
        string output = await RunAsync(ffprobe, Path.GetDirectoryName(Path.GetFullPath(path))!, ct,
            "-v", "error", "-show_entries", "format=duration:stream=duration", "-of",
            "default=noprint_wrappers=1:nokey=1", path);
        foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (double.TryParse(line, NumberStyles.Float, CultureInfo.InvariantCulture, out double duration) &&
                double.IsFinite(duration) && duration > 0)
                return duration;
        }
        throw new InvalidDataException("Không xác định được thời lượng MP3: " + path);
    }

    public static async Task<string> RunAsync(string executable, string cwd, CancellationToken ct,
        params string[] args)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using var process = new Process { StartInfo = start };
        if (!process.Start()) throw new IOException("Không khởi động được: " + executable);
        try
        {
            Task<string> stdout = process.StandardOutput.ReadToEndAsync(ct);
            Task<string> stderr = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            string output = await stdout;
            string errors = await stderr;
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"{Path.GetFileName(executable)} lỗi ({process.ExitCode}): {errors}");
            return output;
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            throw;
        }
    }
}

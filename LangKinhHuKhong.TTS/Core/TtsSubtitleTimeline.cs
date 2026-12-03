using System.Text;

namespace LangKinhHuKhong.TTS.Core;

/// <summary>
/// Builds frame-accurate SRT cues in the SAME synthesis pass that produces one WAV per SpeechPacing.Segment,
/// upgraded with LangKinhHuKhong.Editer's 10ms RMS Hysteresis speech framing (TrueStart / TrueEnd),
/// punctuation-weighted syllable timing, 40ms energy-valley micro-pause splitting, and balanced 2-line wrapping.
/// </summary>
public static class TtsSubtitleTimeline
{
    public sealed record RenderedSegment(string Text, string WavFile, int PauseAfterMs);

    public sealed record MeasuredSegment(
        string Text,
        long FrameCount,
        int PauseAfterMs,
        long SpeechStartFrame = 0,
        long SpeechEndFrame = -1,
        float[]? FrameDb10ms = null);

    public sealed record AnchoredCue(
        TimeSpan Start,
        TimeSpan End,
        string Text,
        TimeSpan CorridorStart,
        TimeSpan CorridorEnd,
        bool SnapStartToSpeech,
        bool SnapEndToSpeech,
        bool SnapEndToValley);

    private sealed record TimedPart(
        string Text,
        TimeSpan Start,
        TimeSpan End,
        TimeSpan CorridorStart,
        TimeSpan CorridorEnd,
        int PauseAfterMs,
        bool IsFirstPart,
        bool IsLastPart);

    public static List<SubtitleCue> FromChunks(
        IReadOnlyList<SpeechPacing.Segment> segments,
        IReadOnlyList<string> wavFiles,
        int initialPauseMs = SpeechPacing.InitialPauseMs,
        int maxCaptionChars = 84,
        double maxCaptionSeconds = 5.4)
    {
        if (segments.Count != wavFiles.Count)
            throw new ArgumentException("Số segment TTS phải bằng số file WAV đã render.");
        var pieces = segments.Select((s, i) => new RenderedSegment(s.Text, wavFiles[i], s.PauseAfterMs)).ToList();
        return FromRendered(pieces, initialPauseMs, maxCaptionChars, maxCaptionSeconds);
    }

    public static List<SubtitleCue> FromRendered(
        IReadOnlyList<RenderedSegment> segments,
        int initialPauseMs,
        int maxCaptionChars = 84,
        double maxCaptionSeconds = 5.4)
    {
        if (segments.Count == 0) return new List<SubtitleCue>();
        if (initialPauseMs < 0 || segments.Any(s => s.PauseAfterMs < 0))
            throw new ArgumentOutOfRangeException(nameof(initialPauseMs));
        if (maxCaptionChars < 30 || maxCaptionSeconds < 1)
            throw new ArgumentException("Giới hạn subtitle không hợp lệ.");

        var envelopes = segments.Select(s => WavPacing.AnalyzeSpeechEnvelope(s.WavFile)).ToArray();
        var fmt = envelopes[0].Format;
        if (envelopes.Any(x => x.Format.SampleRate != fmt.SampleRate || x.Format.BlockAlign != fmt.BlockAlign))
            throw new InvalidDataException("WAV không cùng PCM format; cần đồng nhất trước khi ghép và tính SRT.");

        var measures = segments.Select((s, i) => new MeasuredSegment(
            s.Text,
            envelopes[i].Format.FrameCount,
            s.PauseAfterMs,
            envelopes[i].SpeechStartFrame,
            envelopes[i].SpeechEndFrame,
            envelopes[i].FrameDb10ms)).ToArray();

        return FromMeasured(measures, fmt.SampleRate, initialPauseMs, maxCaptionChars, maxCaptionSeconds);
    }

    public static List<SubtitleCue> FromMeasured(
        IReadOnlyList<MeasuredSegment> segments,
        uint sampleRate,
        int initialPauseMs = SpeechPacing.InitialPauseMs,
        int maxCaptionChars = 84,
        double maxCaptionSeconds = 5.4)
    {
        var anchored = FromMeasuredAnchored(segments, sampleRate, playbackSpeed: 1.0, initialPauseMs, maxCaptionChars, maxCaptionSeconds);
        return anchored.Select(c => new SubtitleCue(c.Start, c.End, c.Text)).ToList();
    }

    /// <summary>
    /// Builds cues together with strict non-overlapping silence corridors in the target playbackSpeed timeline
    /// so Mp3WaveformSrtAligner can lock Start/End directly onto the decoded MP3 waveform without ever bleeding into adjacent sentences.
    /// </summary>
    public static List<AnchoredCue> FromMeasuredAnchored(
        IReadOnlyList<MeasuredSegment> segments,
        uint sampleRate,
        double playbackSpeed = 1.0,
        int initialPauseMs = SpeechPacing.InitialPauseMs,
        int maxCaptionChars = 84,
        double maxCaptionSeconds = 5.4)
    {
        if (segments.Count == 0) return new List<AnchoredCue>();
        if (sampleRate == 0 || initialPauseMs < 0 || segments.Any(s => s.PauseAfterMs < 0 || s.FrameCount <= 0))
            throw new ArgumentOutOfRangeException(nameof(segments), "Thông số PCM/nhịp không hợp lệ.");
        if (maxCaptionChars < 30 || maxCaptionSeconds < 1)
            throw new ArgumentException("Giới hạn subtitle không hợp lệ.");
        if (!double.IsFinite(playbackSpeed) || playbackSpeed <= 0)
            throw new ArgumentOutOfRangeException(nameof(playbackSpeed));

        double effectiveRate = sampleRate * playbackSpeed;
        long frameCursor = SilenceFrames(sampleRate, initialPauseMs);
        long prevSpeechEndFrame = 0;

        var timed = new List<TimedPart>(segments.Count * 2);

        // Pre-compute absolute segment raw start/end + speech start/end frames so corridors are exact
        var rawStarts = new long[segments.Count];
        var rawEnds = new long[segments.Count];
        var spStarts = new long[segments.Count];
        var spEnds = new long[segments.Count];

        long scanCursor = frameCursor;
        for (int i = 0; i < segments.Count; i++)
        {
            var s = segments[i];
            rawStarts[i] = scanCursor;
            rawEnds[i] = checked(scanCursor + s.FrameCount);

            long localStart = Math.Clamp(s.SpeechStartFrame, 0L, Math.Max(0L, s.FrameCount - 1));
            long localEnd = s.SpeechEndFrame > localStart
                ? Math.Min(s.SpeechEndFrame, s.FrameCount)
                : s.FrameCount;
            if (localEnd <= localStart)
            {
                localStart = 0;
                localEnd = s.FrameCount;
            }
            spStarts[i] = scanCursor + localStart;
            spEnds[i] = scanCursor + localEnd;
            scanCursor = checked(rawEnds[i] + SilenceFrames(sampleRate, s.PauseAfterMs));
        }
        long totalStreamFrames = scanCursor;

        for (int i = 0; i < segments.Count; i++)
        {
            var s = segments[i];
            long segStart = rawStarts[i];
            long speechStart = spStarts[i];
            long speechEnd = spEnds[i];

            long prevBound = i == 0 ? 0L : (spEnds[i - 1] + speechStart) / 2;
            prevBound = Math.Max(prevBound, Math.Max(0L, segStart - SilenceFrames(sampleRate, 60)));
            long nextSpeechOrEnd = i + 1 < segments.Count ? spStarts[i + 1] : totalStreamFrames;
            long nextBound = i + 1 < segments.Count ? (speechEnd + nextSpeechOrEnd) / 2 : totalStreamFrames;
            nextBound = Math.Min(nextBound, rawEnds[i] + SilenceFrames(sampleRate, Math.Min(120, s.PauseAfterMs)));

            if (!string.IsNullOrWhiteSpace(s.Text))
            {
                // Effective spoken duration in target playback speed (seconds)
                double spokenSecondsAtSpeed = (speechEnd - speechStart) / effectiveRate;
                var textParts = SplitCaptionText(s.Text.Trim(), maxCaptionChars, spokenSecondsAtSpeed, maxCaptionSeconds);

                if (textParts.Count == 1)
                {
                    timed.Add(new TimedPart(
                        textParts[0],
                        FramesToScaledTime(speechStart, effectiveRate),
                        FramesToScaledTime(speechEnd, effectiveRate),
                        FramesToScaledTime(Math.Min(prevBound, speechStart), effectiveRate),
                        FramesToScaledTime(Math.Max(nextBound, speechEnd), effectiveRate),
                        s.PauseAfterMs,
                        IsFirstPart: true,
                        IsLastPart: true));
                }
                else
                {
                    var weights = textParts.Select(ComputeSpeechWeight).ToArray();
                    double totalWeight = Math.Max(1.0, weights.Sum());
                    double cumulative = 0.0;
                    long speechSpan = speechEnd - speechStart;
                    long minStepFrames = Math.Max(1L, Math.Min(speechSpan / (textParts.Count * 2), SilenceFrames(sampleRate, 280)));

                    var splitFrames = new long[textParts.Count + 1];
                    splitFrames[0] = speechStart;
                    splitFrames[textParts.Count] = speechEnd;

                    for (int p = 0; p < textParts.Count - 1; p++)
                    {
                        cumulative += weights[p];
                        double ratio = cumulative / totalWeight;
                        long proportionalFrame = speechStart + (long)Math.Round(speechSpan * ratio);
                        long minAllowed = splitFrames[p] + minStepFrames;
                        long maxAllowed = speechEnd - minStepFrames * (textParts.Count - 1 - p);

                        long chosenFrame = maxAllowed > minAllowed
                            ? SnapSplitToValleyFrame(
                                s.FrameDb10ms,
                                sampleRate,
                                segStart,
                                proportionalFrame,
                                minAllowed,
                                maxAllowed)
                            : Math.Clamp(proportionalFrame, splitFrames[p] + 1, Math.Max(splitFrames[p] + 1, speechEnd - 1));

                        splitFrames[p + 1] = chosenFrame;
                    }

                    for (int p = 0; p < textParts.Count; p++)
                    {
                        long pStart = splitFrames[p];
                        long pEnd = splitFrames[p + 1];
                        if (pEnd <= pStart) continue;

                        long cStart = p == 0 ? Math.Min(prevBound, pStart) : pStart;
                        long cEnd = p == textParts.Count - 1 ? Math.Max(nextBound, pEnd) : pEnd;

                        timed.Add(new TimedPart(
                            textParts[p],
                            FramesToScaledTime(pStart, effectiveRate),
                            FramesToScaledTime(pEnd, effectiveRate),
                            FramesToScaledTime(cStart, effectiveRate),
                            FramesToScaledTime(cEnd, effectiveRate),
                            p == textParts.Count - 1 ? s.PauseAfterMs : 0,
                            IsFirstPart: p == 0,
                            IsLastPart: p == textParts.Count - 1));
                    }
                }
            }

            prevSpeechEndFrame = speechEnd;
        }

        // Strict clause joining (matching LangKinhHuKhong.Editer):
        // NEVER join across an audible pause >= 180ms or across sentence-ending punctuation,
        // preventing captions from lingering over silence or spilling into the next utterance.
        double maxJoinAcousticGapSec = 0.180 / Math.Max(0.5, Math.Min(playbackSpeed, 2.0));
        var captions = new List<AnchoredCue>(timed.Count);
        StringBuilder? group = null;
        TimeSpan groupStart = TimeSpan.Zero, groupEnd = TimeSpan.Zero;
        TimeSpan groupCorridorStart = TimeSpan.Zero, groupCorridorEnd = TimeSpan.Zero;
        bool groupSnapStart = true, groupSnapEnd = true, groupSnapValley = false;
        int lastPause = 0;

        foreach (var current in timed)
        {
            double acousticGapSec = (current.Start - groupEnd).TotalSeconds;
            bool canJoin = group is not null &&
                           lastPause <= 180 &&
                           acousticGapSec <= maxJoinAcousticGapSec + 0.015 &&
                           !EndsSentence(group.ToString()) &&
                           group.Length + 1 + current.Text.Length <= maxCaptionChars &&
                           (current.End - groupStart).TotalSeconds <= maxCaptionSeconds;

            if (!canJoin)
            {
                if (group is not null)
                {
                    captions.Add(new AnchoredCue(
                        groupStart,
                        groupEnd,
                        WrapSubtitleTwoLines(group.ToString()),
                        groupCorridorStart,
                        groupCorridorEnd,
                        groupSnapStart,
                        groupSnapEnd,
                        groupSnapValley));
                }
                group = new StringBuilder(current.Text);
                groupStart = current.Start;
                groupCorridorStart = current.CorridorStart;
                groupSnapStart = current.IsFirstPart;
            }
            else
            {
                group!.Append(' ').Append(current.Text);
            }

            groupEnd = current.End;
            groupCorridorEnd = current.CorridorEnd;
            groupSnapEnd = current.IsLastPart;
            groupSnapValley = !current.IsLastPart;
            lastPause = current.PauseAfterMs;
        }

        if (group is not null)
        {
            captions.Add(new AnchoredCue(
                groupStart,
                groupEnd,
                WrapSubtitleTwoLines(group.ToString()),
                groupCorridorStart,
                groupCorridorEnd,
                groupSnapStart,
                groupSnapEnd,
                groupSnapValley));
        }

        return captions;
    }

    private static double ComputeSpeechWeight(string part)
    {
        if (string.IsNullOrWhiteSpace(part)) return 1.0;
        double weight = 0.0;
        var words = part.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length <= 1 && ContainsCjk(part))
        {
            foreach (var ch in part)
            {
                if (IsCjk(ch)) weight += 2.2;
                else if (ch is '，' or '、' or '；' or '：' or ',' or ';' or ':') weight += 1.8;
                else if (ch is '。' or '！' or '？' or '…' or '.' or '!' or '?') weight += 2.6;
                else if (!char.IsWhiteSpace(ch)) weight += 0.8;
            }
            return Math.Max(2.0, weight);
        }

        foreach (var w in words)
        {
            int letters = 0;
            foreach (var ch in w)
            {
                if (IsCjk(ch)) letters += 2;
                else if (char.IsLetterOrDigit(ch)) letters++;
            }
            var trimmed = w.AsSpan().TrimEnd("\"”’')]»」』");
            char tail = trimmed.IsEmpty ? '\0' : trimmed[^1];
            double pauseBonus = tail is ',' or ';' or ':' or '，' or '；' or '：' or '–' or '—' ? 1.8
                : tail is '.' or '!' or '?' or '…' or '。' or '！' or '？' ? 2.6
                : 0.0;
            weight += Math.Max(2.0, letters) + pauseBonus;
        }
        return Math.Max(2.0, weight);
    }

    private static long SnapSplitToValleyFrame(
        float[]? frameDb10ms,
        uint sampleRate,
        long segRawStartFrame,
        long proportionalFrame,
        long minAllowedFrame,
        long maxAllowedFrame)
    {
        long clampedTarget = Math.Clamp(proportionalFrame, minAllowedFrame, maxAllowedFrame);
        if (frameDb10ms is null || frameDb10ms.Length < 12)
            return clampedTarget;

        int winSamples = Math.Max(1, (int)Math.Round(sampleRate * 0.010));
        long searchRadius = SilenceFrames(sampleRate, 480);
        long loFrame = Math.Max(minAllowedFrame, clampedTarget - searchRadius);
        long hiFrame = Math.Min(maxAllowedFrame, clampedTarget + searchRadius);
        if (hiFrame <= loFrame + winSamples * 4L)
            return clampedTarget;

        int loWin = Math.Clamp((int)((loFrame - segRawStartFrame) / winSamples), 0, frameDb10ms.Length - 4);
        int hiWin = Math.Clamp((int)((hiFrame - segRawStartFrame) / winSamples), loWin, frameDb10ms.Length - 4);
        int targetWin = Math.Clamp((int)((clampedTarget - segRawStartFrame) / winSamples), loWin, hiWin);
        if (hiWin <= loWin + 2)
            return clampedTarget;

        // Verify non-flat envelope before valley snapping
        float minDb = float.MaxValue, maxDb = float.MinValue;
        for (int w = loWin; w <= hiWin + 3 && w < frameDb10ms.Length; w++)
        {
            if (frameDb10ms[w] < minDb) minDb = frameDb10ms[w];
            if (frameDb10ms[w] > maxDb) maxDb = frameDb10ms[w];
        }
        if (maxDb - minDb < 3.0f)
            return clampedTarget;

        // 40ms (4 x 10ms) sliding energy valley search with gentle proximity bias toward proportional target
        double bestScore = double.MaxValue;
        int bestCenterWin = targetWin;
        double spanWins = Math.Max(1.0, hiWin - loWin);

        for (int w = loWin; w <= hiWin; w++)
        {
            double avgDb = 0.25 * (frameDb10ms[w] + frameDb10ms[w + 1] + frameDb10ms[w + 2] + frameDb10ms[w + 3]);
            int center = w + 2;
            double distPenalty = 3.2 * Math.Abs(center - targetWin) / spanWins;
            double score = avgDb + distPenalty;
            if (score < bestScore)
            {
                bestScore = score;
                bestCenterWin = center;
            }
        }

        long snapped = segRawStartFrame + (long)bestCenterWin * winSamples;
        return Math.Clamp(snapped, minAllowedFrame, maxAllowedFrame);
    }

    private static List<string> SplitCaptionText(string text, int maxChars, double duration, double maxSeconds)
    {
        string clean = text.Trim();
        if (clean.Length <= maxChars && duration <= maxSeconds + 0.6)
            return [clean];

        int partsByTime = duration > maxSeconds ? (int)Math.Ceiling(duration / maxSeconds) : 1;
        int partsByLen = clean.Length > maxChars ? (int)Math.Ceiling(clean.Length / (double)maxChars) : 1;
        int targetParts = Math.Max(partsByTime, partsByLen);
        int desired = targetParts > 1 ? (int)Math.Ceiling(clean.Length / (double)targetParts) + 8 : maxChars;
        int size = Math.Clamp(desired, 30, maxChars);

        var pieces = new List<string>();
        string remainder = clean;
        while (remainder.Length > size)
        {
            int limit = Math.Min(size, remainder.Length - 1);
            int minClauseCut = Math.Max(18, size * 55 / 100);

            // Prefer natural clause punctuation (', ', '; ', ': ') inside [minClauseCut .. limit]
            int punctCut = FindBestPunctuationSpaceCut(remainder, minClauseCut, limit);
            int cut = punctCut >= minClauseCut ? punctCut : remainder.LastIndexOf(' ', limit);

            if (cut < size / 2)
            {
                // CJK or single ultra-long token without spaces: preserve Unicode surrogate pairs
                cut = size;
                if (cut < remainder.Length && char.IsHighSurrogate(remainder[cut - 1]) &&
                    char.IsLowSurrogate(remainder[cut])) cut--;
                if (cut <= 0) break;
                pieces.Add(remainder[..cut]);
                remainder = remainder[cut..].TrimStart();
            }
            else
            {
                // Avoid leaving a tiny 1-2 word orphan at the very end when rebalancing is cleaner
                string tailPreview = remainder[(cut + 1)..].TrimStart();
                if (tailPreview.Length > 0 && tailPreview.Length < 14 && remainder.Length <= maxChars + 14)
                {
                    int balancedMid = remainder.Length / 2;
                    int midLeft = remainder.LastIndexOf(' ', balancedMid);
                    int midRight = remainder.IndexOf(' ', balancedMid);
                    int midCut = (midLeft >= 12 && (midRight < 0 || balancedMid - midLeft <= midRight - balancedMid))
                        ? midLeft
                        : midRight;
                    if (midCut >= 12 && midCut < remainder.Length - 6)
                        cut = midCut;
                }

                pieces.Add(remainder[..cut].TrimEnd());
                remainder = remainder[(cut + 1)..].TrimStart();
            }
        }
        if (remainder.Length > 0) pieces.Add(remainder);
        return pieces;
    }

    private static int FindBestPunctuationSpaceCut(string text, int minIdx, int maxIdx)
    {
        for (int i = maxIdx; i >= minIdx; i--)
        {
            if (text[i] == ' ' && i > 0 && text[i - 1] is ',' or ';' or ':' or '–' or '—')
                return i;
        }
        return -1;
    }

    /// <summary>
    /// Balanced 2-line subtitle wrapper matching LangKinhHuKhong.Editer's WrapSubtitleTwoLines.
    /// Splits near the visual midpoint (preferring punctuation breaks) instead of leaving orphan trailing words.
    /// </summary>
    public static string WrapSubtitleTwoLines(string text, int maxSingleLineChars = 44)
    {
        var clean = text.Trim();
        if (clean.Length <= maxSingleLineChars || clean.Contains('\n'))
            return clean;

        var words = clean.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 4)
            return clean;

        if (clean.Length <= maxSingleLineChars * 2 + 8)
        {
            int targetMid = clean.Length / 2;
            int bestSplitIndex = words.Length / 2;
            int bestScore = int.MaxValue;
            int runningLen = 0;

            for (int i = 1; i < words.Length; i++)
            {
                runningLen += words[i - 1].Length + (i > 1 ? 1 : 0);
                int diff = Math.Abs(runningLen - targetMid);
                char prevTail = words[i - 1][^1];
                int punctBonus = prevTail is ',' or ';' or ':' or '.' or '!' or '?' ? -6 : 0;
                int score = diff + punctBonus;
                if (score < bestScore)
                {
                    bestScore = score;
                    bestSplitIndex = i;
                }
            }

            return string.Join(' ', words[..bestSplitIndex]) + "\n" + string.Join(' ', words[bestSplitIndex..]);
        }

        // Fallback for extra-wide custom maxCaptionChars
        var line = new StringBuilder();
        var result = new List<string>();
        int maxLine = Math.Max(maxSingleLineChars, 48);
        foreach (var word in words)
        {
            if (line.Length > 0 && line.Length + 1 + word.Length > maxLine)
            {
                result.Add(line.ToString());
                line.Clear();
            }
            if (line.Length > 0) line.Append(' ');
            line.Append(word);
        }
        if (line.Length > 0) result.Add(line.ToString());
        return string.Join("\n", result);
    }

    private static bool ContainsCjk(string s) => s.Any(IsCjk);
    private static bool IsCjk(char c) => c is >= '\u3400' and <= '\u9FFF' or
        >= '\u3040' and <= '\u30FF' or >= '\uAC00' and <= '\uD7AF';

    private static bool EndsSentence(string text)
    {
        var t = text.AsSpan().TrimEnd().TrimEnd(" \"'”’)]}»」』");
        return !t.IsEmpty && t[^1] is '.' or '!' or '?' or '…' or '。' or '！' or '？' or '؟' or '۔';
    }

    private static long SilenceFrames(uint sampleRate, int ms) =>
        (long)Math.Round(sampleRate * (double)ms / 1000, MidpointRounding.AwayFromZero);

    private static TimeSpan FramesToScaledTime(long frames, double effectiveSampleRate) =>
        TimeSpan.FromTicks((long)Math.Round(frames * (double)TimeSpan.TicksPerSecond / effectiveSampleRate,
            MidpointRounding.AwayFromZero));
}

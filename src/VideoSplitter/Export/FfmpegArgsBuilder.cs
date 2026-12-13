using System.Globalization;
using System.IO;
using VideoSplitter.Models;

namespace VideoSplitter.Export;

public static class FfmpegArgsBuilder
{
    private const int EncoderTestCrf = 23;

    public static List<string> BuildExportArgs(ExportJob job, string temporaryOutputPath)
    {
        var args = new List<string>(32)
        {
            "-hide_banner",
            "-nostdin",
            "-y",
            "-ss", FormatSeconds(job.Segment.Start),
            "-i", job.Media.Path,
            "-t", FormatSeconds(job.Segment.Duration),
            "-map", "0:v:0",
            "-map", "0:a?",
            "-sn",
            "-dn",
            "-map_chapters", "-1"
        };

        string ext = Path.GetExtension(temporaryOutputPath);
        if (job.Mode == ExportMode.Fast)
        {
            args.Add("-c");
            args.Add("copy");
            args.Add("-avoid_negative_ts");
            args.Add("make_zero");
            if (IsFastStartExtension(ext))
            {
                args.Add("-movflags");
                args.Add("+faststart");
            }
        }
        else
        {
            AppendVideoEncoderArgs(args, job.Encoder, job.Crf);
            args.Add("-c:a");
            args.Add("aac");
            args.Add("-b:a");
            args.Add("192k");

            if (IsFastStartExtension(ext))
            {
                args.Add("-movflags");
                args.Add("+faststart");
            }
        }

        args.Add("-progress");
        args.Add("pipe:1");
        args.Add("-nostats");
        args.Add(temporaryOutputPath);

        return args;
    }

    public static List<string> BuildFastVideoChunkArgs(
        string inputPath,
        TimeSpan start,
        TimeSpan duration,
        string outputPath,
        int? videoTrackTimescale = null,
        bool copyToEnd = false)
    {
        var args = new List<string>(24)
        {
            "-hide_banner",
            "-nostdin",
            "-y",
            "-ss", FormatSeconds(start),
            "-i", inputPath
        };

        if (!copyToEnd)
        {
            args.Add("-t");
            args.Add(FormatSeconds(duration));
        }

        args.Add("-map");
        args.Add("0:v:0");
        args.Add("-an");
        args.Add("-sn");
        args.Add("-dn");
        args.Add("-map_chapters");
        args.Add("-1");
        args.Add("-c:v");
        args.Add("copy");
        args.Add("-avoid_negative_ts");
        args.Add("make_zero");

        if (videoTrackTimescale is > 0)
        {
            args.Add("-video_track_timescale");
            args.Add(videoTrackTimescale.Value.ToString(CultureInfo.InvariantCulture));
        }

        args.Add(outputPath);
        return args;
    }

    public static List<string> BuildFastAudioChunkArgs(
        string inputPath,
        double startSeconds,
        double durationSeconds,
        string outputPath)
    {
        return BuildAudioChunkArgsCore(inputPath, startSeconds, durationSeconds, outputPath, reencodeToAac: false);
    }

    public static List<string> BuildNormalizedAudioChunkArgs(
        string inputPath,
        double startSeconds,
        double durationSeconds,
        string outputPath)
    {
        return BuildAudioChunkArgsCore(inputPath, startSeconds, durationSeconds, outputPath, reencodeToAac: true);
    }

    public static List<string> BuildSilenceAudioChunkArgs(
        double durationSeconds,
        string outputPath)
    {
        double clampedDuration = Math.Max(0.04, durationSeconds);
        return
        [
            "-hide_banner",
            "-nostdin",
            "-y",
            "-f", "lavfi",
            "-i", "anullsrc=channel_layout=stereo:sample_rate=48000",
            "-t", FormatSeconds(clampedDuration),
            "-c:a", "aac",
            "-b:a", "256k",
            outputPath
        ];
    }

    private static List<string> BuildAudioChunkArgsCore(
        string inputPath,
        double startSeconds,
        double durationSeconds,
        string outputPath,
        bool reencodeToAac)
    {
        double clampedStart = Math.Max(0.0, startSeconds);
        double clampedDuration = Math.Max(0.04, durationSeconds);

        var args = new List<string>(32)
        {
            "-hide_banner",
            "-nostdin",
            "-y"
        };

        if (clampedStart > 0.5)
        {
            args.Add("-ss");
            args.Add(FormatSeconds(clampedStart - 0.5));
            args.Add("-i");
            args.Add(inputPath);
            args.Add("-vn");
            args.Add("-ss");
            args.Add("0.5");
        }
        else
        {
            args.Add("-ss");
            args.Add("0");
            args.Add("-i");
            args.Add(inputPath);
            args.Add("-vn");
            if (clampedStart > 0.001)
            {
                args.Add("-ss");
                args.Add(FormatSeconds(clampedStart));
            }
        }

        args.Add("-t");
        args.Add(FormatSeconds(clampedDuration));
        args.Add("-map");
        args.Add("0:a:0");
        args.Add("-sn");
        args.Add("-dn");
        args.Add("-map_chapters");
        args.Add("-1");

        if (reencodeToAac)
        {
            args.Add("-af");
            args.Add("aresample=async=1:first_pts=0");
            args.Add("-c:a");
            args.Add("aac");
            args.Add("-ar");
            args.Add("48000");
            args.Add("-ac");
            args.Add("2");
            args.Add("-b:a");
            args.Add("256k");
        }
        else
        {
            args.Add("-c:a");
            args.Add("copy");
            args.Add("-avoid_negative_ts");
            args.Add("make_zero");
        }

        args.Add(outputPath);

        return args;
    }

    public static List<string> BuildFastConcatArgs(
        string videoListPath,
        string? audioListPath,
        string temporaryOutputPath)
    {
        var args = new List<string>(28)
        {
            "-hide_banner",
            "-nostdin",
            "-y",
            "-f", "concat",
            "-safe", "0",
            "-i", videoListPath
        };

        if (!string.IsNullOrEmpty(audioListPath))
        {
            args.Add("-f");
            args.Add("concat");
            args.Add("-safe");
            args.Add("0");
            args.Add("-i");
            args.Add(audioListPath);
        }

        args.Add("-map");
        args.Add("0:v:0");

        if (!string.IsNullOrEmpty(audioListPath))
        {
            args.Add("-map");
            args.Add("1:a:0");
        }

        args.Add("-sn");
        args.Add("-dn");
        args.Add("-map_chapters");
        args.Add("-1");
        args.Add("-c");
        args.Add("copy");

        string ext = Path.GetExtension(temporaryOutputPath);
        if (IsFastStartExtension(ext))
        {
            args.Add("-movflags");
            args.Add("+faststart");
        }

        args.Add("-progress");
        args.Add("pipe:1");
        args.Add("-nostats");
        args.Add(temporaryOutputPath);

        return args;
    }

    public static string BuildPreciseConcatFilterScript(int segmentCount, bool hasAudio)
    {
        var sb = new System.Text.StringBuilder(segmentCount * 20);
        for (int i = 0; i < segmentCount; i++)
        {
            sb.Append('[').Append(i).Append(":v:0]");
            if (hasAudio)
            {
                sb.Append('[').Append(i).Append(":a:0]");
            }
        }

        sb.Append("concat=n=").Append(segmentCount)
          .Append(":v=1:a=").Append(hasAudio ? "1" : "0")
          .Append(hasAudio ? "[v][a]" : "[v]");
        return sb.ToString();
    }

    public static List<string> BuildPreciseConcatArgs(
        SingleVideoExportJob job,
        string filterArgument,
        bool useFilterScriptFile,
        string temporaryOutputPath)
    {
        var args = new List<string>(job.Segments.Count * 6 + 28)
        {
            "-hide_banner",
            "-nostdin",
            "-y"
        };

        for (int i = 0; i < job.Segments.Count; i++)
        {
            Segment seg = job.Segments[i];
            args.Add("-ss");
            args.Add(FormatSeconds(seg.Start));
            args.Add("-t");
            args.Add(FormatSeconds(seg.Duration));
            args.Add("-i");
            args.Add(job.Media.Path);
        }

        args.Add(useFilterScriptFile ? "-/filter_complex" : "-filter_complex");
        args.Add(filterArgument);
        args.Add("-map");
        args.Add("[v]");

        if (job.Media.HasAudio)
        {
            args.Add("-map");
            args.Add("[a]");
        }

        args.Add("-sn");
        args.Add("-dn");
        args.Add("-map_chapters");
        args.Add("-1");

        AppendVideoEncoderArgs(args, job.Encoder, job.Crf);

        if (job.Media.HasAudio)
        {
            args.Add("-c:a");
            args.Add("aac");
            args.Add("-b:a");
            args.Add("192k");
        }

        string ext = Path.GetExtension(temporaryOutputPath);
        if (IsFastStartExtension(ext))
        {
            args.Add("-movflags");
            args.Add("+faststart");
        }

        args.Add("-progress");
        args.Add("pipe:1");
        args.Add("-nostats");
        args.Add(temporaryOutputPath);

        return args;
    }

    public static bool CanPassFilterComplexInline(string filterScript, IEnumerable<string> inputPaths)
    {
        if (filterScript.Length > 12000)
        {
            return false;
        }

        int totalChars = filterScript.Length + 512;
        foreach (string path in inputPaths)
        {
            totalChars += path.Length + 40;
            if (totalChars > 24000)
            {
                return false;
            }
        }

        return true;
    }

    public static string BuildCompilationFilterScript(
        IReadOnlyList<CompilationClip> clips,
        out bool hasAudio)
    {
        int targetW = 0;
        int targetH = 0;
        long bestArea = -1;
        double targetFps = 0.0;
        bool anyAudio = false;

        for (int i = 0; i < clips.Count; i++)
        {
            MediaInfo media = clips[i].Media;
            if (media.HasAudio)
            {
                anyAudio = true;
            }

            if (media.Width > 0 && media.Height > 0)
            {
                long area = (long)media.Width * media.Height;
                if (area > bestArea)
                {
                    bestArea = area;
                    targetW = media.Width;
                    targetH = media.Height;
                }
            }

            if (media.Fps > 0.0 && double.IsFinite(media.Fps) && media.Fps > targetFps)
            {
                targetFps = media.Fps;
            }
        }

        if (targetW <= 0 || targetH <= 0)
        {
            targetW = 1280;
            targetH = 720;
        }

        targetW = Math.Max(2, (targetW + 1) & ~1);
        targetH = Math.Max(2, (targetH + 1) & ~1);
        targetFps = targetFps > 0.0
            ? Math.Clamp(targetFps, 15.0, 120.0)
            : 30.0;
        string fpsText = FormatExactFps(targetFps);

        hasAudio = anyAudio;

        var sb = new System.Text.StringBuilder(clips.Count * 240 + 64);
        if (clips.Count == 1)
        {
            CompilationClip single = clips[0];
            bool needsScale = single.Media.Width <= 0
                || single.Media.Height <= 0
                || single.Media.Width != targetW
                || single.Media.Height != targetH;

            sb.Append("[0:v:0]");
            if (needsScale)
            {
                sb.Append("scale=").Append(targetW).Append(':').Append(targetH)
                  .Append(":force_original_aspect_ratio=decrease:force_divisible_by=2:flags=lanczos,pad=")
                  .Append(targetW).Append(':').Append(targetH)
                  .Append(":(ow-iw)/2:(oh-ih)/2:black,");
            }

            sb.Append("setsar=1,fps=").Append(fpsText)
              .Append(",format=yuv420p,setpts=PTS-STARTPTS[v]");

            if (anyAudio)
            {
                sb.Append(';');
                sb.Append("[0:a:0]aresample=async=1:first_pts=0,aformat=f=fltp:r=48000:cl=stereo,asetpts=PTS-STARTPTS[a]");
            }

            return sb.ToString();
        }

        for (int i = 0; i < clips.Count; i++)
        {
            CompilationClip clip = clips[i];
            TimeSpan clipDur = clip.Duration > TimeSpan.FromMilliseconds(50)
                ? clip.Duration
                : TimeSpan.FromMilliseconds(50);
            string durText = FormatSeconds(clipDur);

            bool needsScale = clip.Media.Width <= 0
                || clip.Media.Height <= 0
                || clip.Media.Width != targetW
                || clip.Media.Height != targetH;

            sb.Append('[').Append(i).Append(":v:0]");
            if (needsScale)
            {
                sb.Append("scale=").Append(targetW).Append(':').Append(targetH)
                  .Append(":force_original_aspect_ratio=decrease:force_divisible_by=2:flags=lanczos,pad=")
                  .Append(targetW).Append(':').Append(targetH)
                  .Append(":(ow-iw)/2:(oh-ih)/2:black,");
            }

            sb.Append("setsar=1,fps=").Append(fpsText)
              .Append(",format=yuv420p,setpts=PTS-STARTPTS[v").Append(i).Append("];");

            if (anyAudio)
            {
                if (clip.Media.HasAudio)
                {
                    sb.Append('[').Append(i)
                      .Append(":a:0]aresample=async=1:first_pts=0,aformat=f=fltp:r=48000:cl=stereo,atrim=duration=")
                      .Append(durText)
                      .Append(",asetpts=PTS-STARTPTS[a").Append(i).Append("];");
                }
                else
                {
                    sb.Append("anullsrc=cl=stereo:r=48000:d=")
                      .Append(durText)
                      .Append("[a").Append(i).Append("];");
                }
            }
        }

        for (int i = 0; i < clips.Count; i++)
        {
            sb.Append("[v").Append(i).Append(']');
            if (anyAudio)
            {
                sb.Append("[a").Append(i).Append(']');
            }
        }

        sb.Append("concat=n=").Append(clips.Count)
          .Append(":v=1:a=").Append(anyAudio ? "1" : "0")
          .Append(anyAudio ? "[v][a]" : "[v]");

        return sb.ToString();
    }

    public static List<string> BuildCompilationArgs(
        CompilationExportJob job,
        string filterArgument,
        bool useFilterScriptFile,
        bool hasAudio,
        string temporaryOutputPath)
    {
        var args = new List<string>(job.Clips.Count * 6 + 34)
        {
            "-hide_banner",
            "-nostdin",
            "-y"
        };

        for (int i = 0; i < job.Clips.Count; i++)
        {
            CompilationClip clip = job.Clips[i];
            TimeSpan dur = clip.Duration > TimeSpan.FromMilliseconds(50)
                ? clip.Duration
                : TimeSpan.FromMilliseconds(50);

            if (clip.Start > TimeSpan.Zero)
            {
                args.Add("-ss");
                args.Add(FormatSeconds(clip.Start));
            }

            args.Add("-t");
            args.Add(FormatSeconds(dur));
            args.Add("-i");
            args.Add(clip.Media.Path);
        }

        args.Add(useFilterScriptFile ? "-/filter_complex" : "-filter_complex");
        args.Add(filterArgument);
        args.Add("-map");
        args.Add("[v]");

        if (hasAudio)
        {
            args.Add("-map");
            args.Add("[a]");
        }

        args.Add("-sn");
        args.Add("-dn");
        args.Add("-map_chapters");
        args.Add("-1");
        args.Add("-fps_mode");
        args.Add("cfr");

        AppendVideoEncoderArgs(args, job.Encoder, job.Crf);

        if (hasAudio)
        {
            args.Add("-c:a");
            args.Add("aac");
            args.Add("-b:a");
            args.Add("256k");
        }

        string ext = Path.GetExtension(temporaryOutputPath);
        if (IsFastStartExtension(ext))
        {
            args.Add("-movflags");
            args.Add("+faststart");
        }

        args.Add("-progress");
        args.Add("pipe:1");
        args.Add("-nostats");
        args.Add(temporaryOutputPath);

        return args;
    }

    public static List<string> BuildEncoderTestArgs(EncoderKind encoder)
    {
        var args = new List<string>(24)
        {
            "-hide_banner",
            "-nostdin",
            "-f", "lavfi",
            "-i", "testsrc2=size=1280x720:rate=30:duration=1"
        };

        AppendVideoEncoderArgs(args, encoder, EncoderTestCrf);

        args.Add("-f");
        args.Add("null");
        args.Add("-");

        return args;
    }

    private static string FormatSeconds(double seconds)
    {
        double safe = Math.Max(0.0, seconds);
        return safe.ToString("0.######", CultureInfo.InvariantCulture);
    }

    private static void AppendVideoEncoderArgs(List<string> args, EncoderKind encoder, int crf)
    {
        string crfText = crf.ToString(CultureInfo.InvariantCulture);

        args.Add("-pix_fmt");
        args.Add("yuv420p");

        switch (encoder)
        {
            case EncoderKind.Cpu:
                args.Add("-c:v");
                args.Add("libx264");
                args.Add("-preset");
                args.Add("veryfast");
                args.Add("-crf");
                args.Add(crfText);
                break;

            case EncoderKind.Nvenc:
                args.Add("-c:v");
                args.Add("h264_nvenc");
                args.Add("-preset");
                args.Add("p4");
                args.Add("-rc");
                args.Add("vbr");
                args.Add("-cq");
                args.Add(crfText);
                args.Add("-b:v");
                args.Add("0");
                break;

            case EncoderKind.Qsv:
                args.Add("-c:v");
                args.Add("h264_qsv");
                args.Add("-preset");
                args.Add("veryfast");
                args.Add("-global_quality");
                args.Add(crfText);
                break;

            case EncoderKind.Amf:
                args.Add("-c:v");
                args.Add("h264_amf");
                args.Add("-quality");
                args.Add("balanced");
                args.Add("-rc");
                args.Add("cqp");
                args.Add("-qp_i");
                args.Add(crfText);
                args.Add("-qp_p");
                args.Add(crfText);
                args.Add("-qp_b");
                args.Add(crfText);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(encoder), encoder, "Encodeur inconnu.");
        }
    }

    private static string FormatSeconds(TimeSpan duration)
    {
        double seconds = Math.Max(0.0, duration.TotalSeconds);
        return seconds.ToString("0.###", CultureInfo.InvariantCulture);
    }

    private static string FormatExactFps(double fps)
    {
        if (!double.IsFinite(fps) || fps <= 0.0)
        {
            return "30";
        }

        if (Math.Abs(fps - (24000.0 / 1001.0)) <= 0.005)
        {
            return "24000/1001";
        }

        if (Math.Abs(fps - (30000.0 / 1001.0)) <= 0.005)
        {
            return "30000/1001";
        }

        if (Math.Abs(fps - (48000.0 / 1001.0)) <= 0.005)
        {
            return "48000/1001";
        }

        if (Math.Abs(fps - (60000.0 / 1001.0)) <= 0.005)
        {
            return "60000/1001";
        }

        if (Math.Abs(fps - (120000.0 / 1001.0)) <= 0.005)
        {
            return "120000/1001";
        }

        double nearestInt = Math.Round(fps);
        if (nearestInt >= 1.0 && Math.Abs(fps - nearestInt) <= 0.005)
        {
            return ((int)nearestInt).ToString(CultureInfo.InvariantCulture);
        }

        return Math.Round(fps, 3).ToString("0.###", CultureInfo.InvariantCulture);
    }

    private static bool IsFastStartExtension(string? extension)
    {
        return string.Equals(extension, ".mp4", StringComparison.OrdinalIgnoreCase)
               || string.Equals(extension, ".m4v", StringComparison.OrdinalIgnoreCase)
               || string.Equals(extension, ".mov", StringComparison.OrdinalIgnoreCase);
    }
}

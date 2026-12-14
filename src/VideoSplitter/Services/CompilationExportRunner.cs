using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using CliWrap;
using CliWrap.Buffered;
using CliWrap.EventStream;
using VideoSplitter.Export;
using VideoSplitter.Models;

namespace VideoSplitter.Services;

internal sealed class CompilationExportRunner
{
    private const int MaxStderrLines = 30;
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private static readonly HashSet<string> Mp4CompatibleVideoCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "h264", "hevc", "mpeg4", "av1"
    };

    private static readonly HashSet<string> Mp4CompatibleAudioCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "aac", "mp3", "ac3", "eac3", "alac", "opus", "mp2", "flac"
    };

    private readonly IAppLogger _logger;
    private readonly IFfmpegService _ffmpegService;
    private readonly string _ffmpegPath;
    private readonly string _ffprobePath;

    public CompilationExportRunner(
        IAppLogger logger,
        IFfmpegService ffmpegService,
        string ffmpegPath,
        string ffprobePath)
    {
        _logger = logger;
        _ffmpegService = ffmpegService;
        _ffmpegPath = ffmpegPath;
        _ffprobePath = ffprobePath;
    }

    public async Task<ExportResult> RunAsync(
        CompilationExportJob job,
        IProgress<ExportProgress> progress,
        CancellationToken ct)
    {
        if (job.IsSkipped)
        {
            return new ExportResult(ExportOutcome.Skipped, null, null, job.OutputPath, null, TimeSpan.Zero);
        }

        if (ct.IsCancellationRequested)
        {
            return new ExportResult(ExportOutcome.Cancelled, "Export annulé", null, null, null, TimeSpan.Zero);
        }

        if (job.Clips.Count == 0)
        {
            return new ExportResult(ExportOutcome.Failed, "Aucune vidéo à compiler.", null, null, null, TimeSpan.Zero);
        }

        if (!File.Exists(_ffmpegPath))
        {
            string detail = $"Chemin attendu : {_ffmpegPath}";
            _logger.Error($"Compilation impossible : ffmpeg.exe introuvable. {detail}");
            return new ExportResult(
                ExportOutcome.Failed,
                "L'outil ffmpeg.exe est introuvable dans Assets\\ffmpeg.",
                detail,
                null,
                null,
                TimeSpan.Zero);
        }

        (CompilationExportJob? sanitizedJob, ExportResult? validationError) = SanitizeJobClips(job);
        if (validationError is not null || sanitizedJob is null)
        {
            return validationError ?? new ExportResult(ExportOutcome.Failed, "Aucune vidéo à compiler.", null, null, null, TimeSpan.Zero);
        }

        bool allFullDuration = AreAllClipsFullDuration(sanitizedJob.Clips);
        if (File.Exists(_ffprobePath) && (sanitizedJob.Mode == ExportMode.Fast || allFullDuration))
        {
            ExportResult? fastResult = await TryRunFastLosslessAsync(sanitizedJob, progress, ct).ConfigureAwait(false);
            if (fastResult is not null)
            {
                return fastResult;
            }

            if (ct.IsCancellationRequested)
            {
                return new ExportResult(ExportOutcome.Cancelled, "Export annulé", null, null, null, TimeSpan.Zero);
            }

            progress.Report(new ExportProgress(sanitizedJob.JobId, 0.0, TimeSpan.Zero));
        }

        return await RunReencodedAsync(sanitizedJob, progress, ct).ConfigureAwait(false);
    }

    private async Task<ExportResult?> TryRunFastLosslessAsync(
        CompilationExportJob job,
        IProgress<ExportProgress> progress,
        CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();

        Dictionary<string, ClipStreamSignature?> signatures = await ProbeDistinctClipsAsync(job.Clips, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        CompatibilityDecision compatibility = EvaluateCompatibility(job.Clips, signatures);
        if (!compatibility.CanCopyVideo)
        {
            _logger.Info($"Compilation sans perte directe non applicable ({compatibility.Reason}). Passage en encodage haute qualité.");
            return null;
        }

        string partPath = ExportPlanner.GetTemporaryPartPath(job.OutputPath);
        string tempDir = Path.Combine(Path.GetTempPath(), "VideoSplitter", $"compile_fast_{Guid.NewGuid():N}");
        await ExportService.DeleteFileWithRetriesAsync(partPath, _logger).ConfigureAwait(false);

        try
        {
            Directory.CreateDirectory(tempDir);
            progress.Report(new ExportProgress(job.JobId, 0.05, stopwatch.Elapsed));

            double totalWeightSec = 0.0;
            for (int i = 0; i < job.Clips.Count; i++)
            {
                totalWeightSec += Math.Max(0.1, job.Clips[i].Duration.TotalSeconds);
            }
            totalWeightSec = Math.Max(0.1, totalWeightSec);

            bool outputHasAudio = compatibility.AnyClipHasAudio;
            var videoChunks = new List<(string Path, double DurationSec)>(job.Clips.Count);
            var audioChunks = new List<(string Path, double DurationSec)>(job.Clips.Count);
            var keyframeCache = new Dictionary<string, IReadOnlyList<double>>(StringComparer.OrdinalIgnoreCase);

            double completedSec = 0.0;
            double totalVideoDurationSec = 0.0;

            _logger.Info(
                $"Démarrage compilation sans perte ({job.Clips.Count} plan(s), Audio={(outputHasAudio ? (compatibility.CanCopyAudioDirect ? "copie directe" : "AAC 48kHz") : "aucun")}, Timescale={compatibility.VideoTimescale?.ToString(CultureInfo.InvariantCulture) ?? "auto"})");

            for (int i = 0; i < job.Clips.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                CompilationClip clip = job.Clips[i];

                string vChunkPath = Path.Combine(tempDir, $"v_{i:D4}.mp4");
                bool copyToEnd = clip.Media.Duration > TimeSpan.Zero
                    && clip.End >= clip.Media.Duration - TimeSpan.FromMilliseconds(20);

                List<string> vArgs = FfmpegArgsBuilder.BuildFastVideoChunkArgs(
                    clip.Media.Path,
                    clip.Start,
                    clip.Duration,
                    vChunkPath,
                    compatibility.VideoTimescale,
                    copyToEnd);

                (int vCode, string vStderr) = await RunSimpleFfmpegAsync(vArgs, ct).ConfigureAwait(false);
                if (vCode != 0 || !ExportService.TryGetNonEmptyFileLength(vChunkPath, out _))
                {
                    _logger.Warn($"Extraction vidéo sans perte impossible sur le plan #{i + 1} ('{Path.GetFileName(clip.Media.Path)}', code {vCode}) : {vStderr}. Repli vers ré-encodage.");
                    return null;
                }

                double chunkVideoDur = await ProbeVideoDurationAsync(vChunkPath, clip.Media.Fps, ct).ConfigureAwait(false);
                if (chunkVideoDur <= 0.0)
                {
                    chunkVideoDur = Math.Max(0.1, clip.Duration.TotalSeconds);
                }

                videoChunks.Add((vChunkPath, chunkVideoDur));
                totalVideoDurationSec += chunkVideoDur;

                if (outputHasAudio)
                {
                    double audioTargetDur = Math.Max(0.04, chunkVideoDur - 0.020);
                    string aChunkPath = Path.Combine(tempDir, $"a_{i:D4}.mp4");

                    if (clip.Media.HasAudio)
                    {
                        double videoStartSec = 0.0;
                        if (clip.Start > TimeSpan.FromMilliseconds(1))
                        {
                            if (!keyframeCache.TryGetValue(clip.Media.Path, out IReadOnlyList<double>? keyframes))
                            {
                                keyframes = await _ffmpegService.GetKeyframesAsync(clip.Media.Path, clip.Media, ct).ConfigureAwait(false);
                                keyframeCache[clip.Media.Path] = keyframes;
                            }

                            videoStartSec = SingleVideoExportRunner.ResolveSegmentVideoStartSeconds(
                                clip.Start,
                                keyframes,
                                clip.Media.Fps);
                        }

                        bool reencodeAudio = !compatibility.CanCopyAudioDirect;
                        List<string> aArgs = reencodeAudio
                            ? FfmpegArgsBuilder.BuildNormalizedAudioChunkArgs(clip.Media.Path, videoStartSec, audioTargetDur, aChunkPath)
                            : FfmpegArgsBuilder.BuildFastAudioChunkArgs(clip.Media.Path, videoStartSec, audioTargetDur, aChunkPath);

                        (int aCode, string aStderr) = await RunSimpleFfmpegAsync(aArgs, ct).ConfigureAwait(false);
                        if (aCode != 0 || !ExportService.TryGetNonEmptyFileLength(aChunkPath, out _))
                        {
                            _logger.Warn($"Extraction audio sans perte impossible sur le plan #{i + 1} (code {aCode}) : {aStderr}. Repli vers ré-encodage.");
                            return null;
                        }

                        double actualAudioDur = await ProbeAudioDurationAsync(aChunkPath, ct).ConfigureAwait(false);
                        if (actualAudioDur <= 0.01 || (chunkVideoDur > 0.35 && actualAudioDur < chunkVideoDur - 0.25))
                        {
                            _logger.Warn($"Audio absent ou trop court sur le plan #{i + 1} ({actualAudioDur:F2} s < {chunkVideoDur:F2} s). Repli vers ré-encodage.");
                            return null;
                        }

                        if (actualAudioDur > chunkVideoDur + 0.002 && chunkVideoDur > 0.08)
                        {
                            double tighterDur = Math.Max(0.04, chunkVideoDur - 0.045);
                            List<string> retryArgs = reencodeAudio
                                ? FfmpegArgsBuilder.BuildNormalizedAudioChunkArgs(clip.Media.Path, videoStartSec, tighterDur, aChunkPath)
                                : FfmpegArgsBuilder.BuildFastAudioChunkArgs(clip.Media.Path, videoStartSec, tighterDur, aChunkPath);

                            (int retryCode, _) = await RunSimpleFfmpegAsync(retryArgs, ct).ConfigureAwait(false);
                            if (retryCode != 0 || !ExportService.TryGetNonEmptyFileLength(aChunkPath, out _))
                            {
                                _logger.Warn($"Ajustement audio échoué sur le plan #{i + 1}. Repli vers ré-encodage.");
                                return null;
                            }
                        }
                    }
                    else
                    {
                        List<string> silenceArgs = FfmpegArgsBuilder.BuildSilenceAudioChunkArgs(audioTargetDur, aChunkPath);
                        (int sCode, string sStderr) = await RunSimpleFfmpegAsync(silenceArgs, ct).ConfigureAwait(false);
                        if (sCode != 0 || !ExportService.TryGetNonEmptyFileLength(aChunkPath, out _))
                        {
                            _logger.Warn($"Génération audio silence échouée sur le plan #{i + 1} : {sStderr}. Repli vers ré-encodage.");
                            return null;
                        }
                    }

                    audioChunks.Add((aChunkPath, chunkVideoDur));
                }

                completedSec += Math.Max(0.1, clip.Duration.TotalSeconds);
                double prepFraction = Math.Clamp(0.05 + ((completedSec / totalWeightSec) * 0.75), 0.05, 0.80);
                progress.Report(new ExportProgress(job.JobId, prepFraction, stopwatch.Elapsed));
            }

            ct.ThrowIfCancellationRequested();

            string videoListPath = Path.Combine(tempDir, "video_concat.txt");
            await WriteFfconcatFileAsync(videoListPath, videoChunks, ct).ConfigureAwait(false);

            string? audioListPath = null;
            if (outputHasAudio && audioChunks.Count == videoChunks.Count)
            {
                audioListPath = Path.Combine(tempDir, "audio_concat.txt");
                await WriteFfconcatFileAsync(audioListPath, audioChunks, ct).ConfigureAwait(false);
            }

            List<string> concatArgs = FfmpegArgsBuilder.BuildFastConcatArgs(videoListPath, audioListPath, partPath);
            double concatTotalUs = Math.Max(1.0, totalVideoDurationSec * 1_000_000.0);
            var concatProgress = new Progress<ExportProgress>(p =>
            {
                double combined = Math.Clamp(0.80 + (p.Fraction * 0.20), 0.80, 1.0);
                progress.Report(new ExportProgress(job.JobId, combined, stopwatch.Elapsed));
            });

            (int exitCode, string stderrTail) = await RunFfmpegWithProgressAsync(
                concatArgs,
                job.JobId,
                concatTotalUs,
                belowNormalPriority: false,
                stopwatch,
                concatProgress,
                ct).ConfigureAwait(false);

            stopwatch.Stop();

            if (exitCode == 0 && ExportService.TryGetNonEmptyFileLength(partPath, out long finalBytes))
            {
                try
                {
                    await MoveFileWithRetriesAsync(partPath, job.OutputPath, _logger).ConfigureAwait(false);
                    progress.Report(new ExportProgress(job.JobId, 1.0, stopwatch.Elapsed));
                    _logger.Info(
                        $"Compilation sans perte réussie : {job.OutputPath} | Plans={job.Clips.Count} | Durée={stopwatch.Elapsed.TotalSeconds:F2} s | Taille={finalBytes} octets");

                    return new ExportResult(
                        ExportOutcome.Success,
                        null,
                        null,
                        job.OutputPath,
                        null,
                        stopwatch.Elapsed);
                }
                catch (Exception ex)
                {
                    await ExportService.DeleteFileWithRetriesAsync(partPath, _logger).ConfigureAwait(false);
                    _logger.Error($"Impossible de finaliser la compilation '{job.OutputPath}'", ex);
                    string message = ex is UnauthorizedAccessException
                        ? "Accès refusé au dossier ou au fichier de sortie"
                        : "Impossible d'écrire le fichier de compilation final";
                    return new ExportResult(ExportOutcome.Failed, message, ex.ToString(), null, null, stopwatch.Elapsed);
                }
            }

            await ExportService.DeleteFileWithRetriesAsync(partPath, _logger).ConfigureAwait(false);
            _logger.Warn($"Échec de l'assemblage concat sans perte (code {exitCode}) : {stderrTail}. Repli vers ré-encodage haute qualité.");
            return null;
        }
        catch (OperationCanceledException)
        {
            await ExportService.DeleteFileWithRetriesAsync(partPath, _logger).ConfigureAwait(false);
            _logger.Info($"Compilation sans perte annulée : {job.OutputPath}");
            throw;
        }
        catch (Exception ex)
        {
            await ExportService.DeleteFileWithRetriesAsync(partPath, _logger).ConfigureAwait(false);
            _logger.Warn($"Erreur inattendue lors de la compilation sans perte ({ex.Message}). Repli vers ré-encodage haute qualité.");
            return null;
        }
        finally
        {
            TryDeleteDirectoryRecursive(tempDir);
        }
    }

    private async Task<ExportResult> RunReencodedAsync(
        CompilationExportJob job,
        IProgress<ExportProgress> progress,
        CancellationToken ct)
    {
        (CompilationExportJob preparedJob, HashSet<int>? forceScaleIndices) = await PrepareReencodedJobAsync(job, ct).ConfigureAwait(false);

        ExportResult firstAttempt = await RunReencodedAttemptAsync(
            preparedJob,
            forceScaleIndices,
            preparedJob.Encoder,
            progress,
            ct).ConfigureAwait(false);

        if (firstAttempt.Outcome == ExportOutcome.Failed
            && preparedJob.AllowCpuFallback
            && preparedJob.Encoder != EncoderKind.Cpu
            && !ct.IsCancellationRequested)
        {
            _logger.Warn(
                $"Échec de l'encodeur matériel {preparedJob.Encoder} pour la compilation. Repli automatique sur CPU (libx264). Détails : {firstAttempt.TechnicalDetails}");

            progress.Report(new ExportProgress(preparedJob.JobId, 0.0, TimeSpan.Zero));
            return await RunReencodedAttemptAsync(
                preparedJob,
                forceScaleIndices,
                EncoderKind.Cpu,
                progress,
                ct).ConfigureAwait(false);
        }

        return firstAttempt;
    }

    private async Task<(CompilationExportJob Job, HashSet<int>? ForceScaleIndices)> PrepareReencodedJobAsync(
        CompilationExportJob job,
        CancellationToken ct)
    {
        if (!File.Exists(_ffprobePath))
        {
            return (job, null);
        }

        Dictionary<string, ClipStreamSignature?> signatures = await ProbeDistinctClipsAsync(job.Clips, ct).ConfigureAwait(false);
        var updatedClips = new List<CompilationClip>(job.Clips.Count);
        HashSet<int>? forceScaleIndices = null;
        bool clipsChanged = false;

        for (int i = 0; i < job.Clips.Count; i++)
        {
            CompilationClip clip = job.Clips[i];
            if (signatures.TryGetValue(clip.Media.Path, out ClipStreamSignature? sig) && sig is not null)
            {
                if (sig.HasAudio != clip.Media.HasAudio)
                {
                    clip = clip with { Media = clip.Media with { HasAudio = sig.HasAudio } };
                    clipsChanged = true;
                }

                if (!string.Equals(sig.SampleAspectRatio, "1:1", StringComparison.Ordinal))
                {
                    forceScaleIndices ??= new HashSet<int>();
                    forceScaleIndices.Add(i);
                }
            }

            updatedClips.Add(clip);
        }

        CompilationExportJob preparedJob = clipsChanged ? job with { Clips = updatedClips } : job;
        return (preparedJob, forceScaleIndices);
    }

    private async Task<ExportResult> RunReencodedAttemptAsync(
        CompilationExportJob job,
        IReadOnlySet<int>? forceScaleIndices,
        EncoderKind encoderToUse,
        IProgress<ExportProgress> progress,
        CancellationToken ct)
    {
        if (job.Clips.Count <= 8)
        {
            (ExportResult? singlePassResult, bool shouldFallbackToStaged) = await TryRunSinglePassReencodedAsync(
                job,
                forceScaleIndices,
                encoderToUse,
                progress,
                ct).ConfigureAwait(false);

            if (singlePassResult is not null && !shouldFallbackToStaged)
            {
                return singlePassResult;
            }

            if (ct.IsCancellationRequested)
            {
                return singlePassResult ?? new ExportResult(ExportOutcome.Cancelled, "Export annulé", null, null, encoderToUse, TimeSpan.Zero);
            }

            progress.Report(new ExportProgress(job.JobId, 0.0, TimeSpan.Zero));
        }

        return await RunStagedReencodedAsync(
            job,
            forceScaleIndices,
            encoderToUse,
            progress,
            ct).ConfigureAwait(false);
    }

    private async Task<(ExportResult? Result, bool ShouldFallbackToStaged)> TryRunSinglePassReencodedAsync(
        CompilationExportJob job,
        IReadOnlySet<int>? forceScaleIndices,
        EncoderKind encoderToUse,
        IProgress<ExportProgress> progress,
        CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        string partPath = ExportPlanner.GetTemporaryPartPath(job.OutputPath);
        string filterScript = FfmpegArgsBuilder.BuildCompilationFilterScript(job.Clips, out bool hasAudio, forceScaleIndices);
        bool useFilterFile = !FfmpegArgsBuilder.CanPassFilterComplexInline(filterScript, job.Clips.Select(c => c.Media.Path));
        string? tempDir = useFilterFile
            ? Path.Combine(Path.GetTempPath(), "VideoSplitter", $"compile_{Guid.NewGuid():N}")
            : null;
        string commandLineText = string.Empty;
        await ExportService.DeleteFileWithRetriesAsync(partPath, _logger).ConfigureAwait(false);

        try
        {
            string filterArgument = filterScript;
            if (useFilterFile && tempDir is not null)
            {
                Directory.CreateDirectory(tempDir);
                string filterScriptPath = Path.Combine(tempDir, "filter_compile.txt");
                await File.WriteAllTextAsync(filterScriptPath, filterScript, Utf8NoBom, ct).ConfigureAwait(false);
                filterArgument = filterScriptPath;
            }

            CompilationExportJob effectiveJob = job with { Encoder = encoderToUse };
            string? currentFpsSyncArg = "-fps_mode";
            bool useAltFilterFlag = false;

            List<string> BuildArgsForAttempt()
            {
                List<string> built = FfmpegArgsBuilder.BuildCompilationArgs(
                    effectiveJob,
                    filterArgument,
                    useFilterFile,
                    hasAudio,
                    partPath,
                    currentFpsSyncArg);

                if (useFilterFile && useAltFilterFlag)
                {
                    int idx = built.IndexOf("-/filter_complex");
                    if (idx >= 0)
                    {
                        built[idx] = "-filter_complex_script";
                    }
                }

                return built;
            }

            List<string> args = BuildArgsForAttempt();
            commandLineText = FormatCommandLine(args);

            _logger.Info($"Démarrage compilation ré-encodée directe ({job.Clips.Count} plan(s), Encodeur={encoderToUse}) : ffmpeg {commandLineText}");

            double totalDurationUs = 0.0;
            for (int i = 0; i < job.Clips.Count; i++)
            {
                totalDurationUs += Math.Max(0.1, job.Clips[i].Duration.TotalSeconds) * 1_000_000.0;
            }
            totalDurationUs = Math.Max(1.0, totalDurationUs);

            (int exitCode, string stderrTail) = await RunFfmpegWithProgressAsync(
                args,
                job.JobId,
                totalDurationUs,
                belowNormalPriority: encoderToUse == EncoderKind.Cpu,
                stopwatch,
                progress,
                ct).ConfigureAwait(false);

            for (int retry = 0; retry < 3 && exitCode != 0 && !ct.IsCancellationRequested; retry++)
            {
                bool adjusted = false;
                if (useFilterFile && !useAltFilterFlag && IsFilterScriptFlagUnsupported(stderrTail))
                {
                    useAltFilterFlag = true;
                    adjusted = true;
                }
                else if (currentFpsSyncArg == "-fps_mode" && IsFpsModeUnsupported(stderrTail))
                {
                    currentFpsSyncArg = "-vsync";
                    adjusted = true;
                }
                else if (currentFpsSyncArg == "-vsync" && IsVsyncUnsupported(stderrTail))
                {
                    currentFpsSyncArg = null;
                    adjusted = true;
                }

                if (!adjusted)
                {
                    break;
                }

                args = BuildArgsForAttempt();
                commandLineText = FormatCommandLine(args);
                await ExportService.DeleteFileWithRetriesAsync(partPath, _logger).ConfigureAwait(false);
                (exitCode, stderrTail) = await RunFfmpegWithProgressAsync(
                    args,
                    job.JobId,
                    totalDurationUs,
                    belowNormalPriority: encoderToUse == EncoderKind.Cpu,
                    stopwatch,
                    progress,
                    ct).ConfigureAwait(false);
            }

            stopwatch.Stop();

            if (exitCode == 0 && ExportService.TryGetNonEmptyFileLength(partPath, out long partSize))
            {
                try
                {
                    await MoveFileWithRetriesAsync(partPath, job.OutputPath, _logger).ConfigureAwait(false);
                    progress.Report(new ExportProgress(job.JobId, 1.0, stopwatch.Elapsed));

                    _logger.Info(
                        $"Compilation réussie : {job.OutputPath} | Encodeur={encoderToUse} | Durée={stopwatch.Elapsed.TotalSeconds:F2} s | Taille={partSize} octets");

                    return (new ExportResult(
                        ExportOutcome.Success,
                        null,
                        null,
                        job.OutputPath,
                        encoderToUse,
                        stopwatch.Elapsed), false);
                }
                catch (Exception ex)
                {
                    await ExportService.DeleteFileWithRetriesAsync(partPath, _logger).ConfigureAwait(false);
                    _logger.Error($"Impossible de finaliser la compilation '{job.OutputPath}'", ex);
                    string message = ex is UnauthorizedAccessException
                        ? "Accès refusé au dossier ou au fichier de sortie"
                        : "Impossible d'écrire le fichier de compilation final";
                    return (new ExportResult(
                        ExportOutcome.Failed,
                        message,
                        ex.ToString(),
                        null,
                        encoderToUse,
                        stopwatch.Elapsed), false);
                }
            }

            await ExportService.DeleteFileWithRetriesAsync(partPath, _logger).ConfigureAwait(false);

            if (job.AllowCpuFallback && encoderToUse != EncoderKind.Cpu && IsLikelyEncoderFailure(stderrTail))
            {
                string userError = ExportService.TranslateStderrToFrench(stderrTail, exitCode, ExportMode.Precise);
                string technicalDetails = $"Commande : ffmpeg {commandLineText}{Environment.NewLine}Code de sortie : {exitCode}{Environment.NewLine}{stderrTail}";
                _logger.Error($"Échec encodeur matériel compilation '{job.OutputPath}' (code {exitCode}) : {stderrTail}");
                return (new ExportResult(
                    ExportOutcome.Failed,
                    userError,
                    technicalDetails,
                    null,
                    encoderToUse,
                    stopwatch.Elapsed), false);
            }

            _logger.Warn($"Échec compilation directe en une passe (code {exitCode}) : {stderrTail}. Passage en mode normalisé par segments (.mov).");
            return (null, true);
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            await ExportService.DeleteFileWithRetriesAsync(partPath, _logger).ConfigureAwait(false);
            _logger.Info($"Compilation annulée : {job.OutputPath}");
            return (new ExportResult(ExportOutcome.Cancelled, "Export annulé", null, null, encoderToUse, stopwatch.Elapsed), false);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            await ExportService.DeleteFileWithRetriesAsync(partPath, _logger).ConfigureAwait(false);
            _logger.Warn($"Erreur compilation directe ({ex.Message}). Passage en mode normalisé par segments (.mov).");
            return (null, true);
        }
        finally
        {
            if (tempDir is not null)
            {
                TryDeleteDirectoryRecursive(tempDir);
            }
        }
    }

    private async Task<ExportResult> RunStagedReencodedAsync(
        CompilationExportJob job,
        IReadOnlySet<int>? forceScaleIndices,
        EncoderKind encoderToUse,
        IProgress<ExportProgress> progress,
        CancellationToken ct)
    {
        var stopwatch = Stopwatch.StartNew();
        string partPath = ExportPlanner.GetTemporaryPartPath(job.OutputPath);
        string tempDir = Path.Combine(Path.GetTempPath(), "VideoSplitter", $"compile_staged_{Guid.NewGuid():N}");
        await ExportService.DeleteFileWithRetriesAsync(partPath, _logger).ConfigureAwait(false);

        try
        {
            Directory.CreateDirectory(tempDir);
            (int targetW, int targetH, string fpsText, bool anyAudio) = FfmpegArgsBuilder.ComputeCompilationTargetSpec(job.Clips);

            double totalWeightSec = 0.0;
            for (int i = 0; i < job.Clips.Count; i++)
            {
                totalWeightSec += Math.Max(0.1, job.Clips[i].Duration.TotalSeconds);
            }
            totalWeightSec = Math.Max(0.1, totalWeightSec);

            _logger.Info(
                $"Démarrage compilation normalisée par segments (.mov) : {job.Clips.Count} plan(s), Cible={targetW}x{targetH}@{fpsText}fps, Audio={(anyAudio ? "oui" : "non")}, Encodeur={encoderToUse}");

            var stagedChunks = new List<string>(job.Clips.Count);
            string? preferredFpsSyncArg = "-fps_mode";
            double completedSec = 0.0;
            double totalVideoDurationSec = 0.0;

            for (int i = 0; i < job.Clips.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                CompilationClip clip = job.Clips[i];
                double clipWeight = Math.Max(0.1, clip.Duration.TotalSeconds);
                double clipStartFraction = (completedSec / totalWeightSec) * 0.90;
                double clipSpanFraction = (clipWeight / totalWeightSec) * 0.90;

                string chunkPath = Path.Combine(tempDir, $"chunk_{i:D4}.mov");
                bool forceScale = forceScaleIndices?.Contains(i) == true;

                (bool ok, string? updatedFpsArg, int failCode, string failCmd, string failStderr) =
                    await NormalizeSingleStagedChunkAsync(
                        clip,
                        job.JobId,
                        targetW,
                        targetH,
                        fpsText,
                        anyAudio,
                        forceScale,
                        encoderToUse,
                        job.Crf,
                        job.AllowCpuFallback,
                        chunkPath,
                        preferredFpsSyncArg,
                        stopwatch,
                        clipStartFraction,
                        clipSpanFraction,
                        progress,
                        ct).ConfigureAwait(false);

                preferredFpsSyncArg = updatedFpsArg;

                if (!ok)
                {
                    stopwatch.Stop();
                    string userError = ExportService.TranslateStderrToFrench(failStderr, failCode, ExportMode.Precise);
                    string technicalDetails = $"Plan #{i + 1} ({Path.GetFileName(clip.Media.Path)}) : ffmpeg {failCmd}{Environment.NewLine}Code de sortie : {failCode}{Environment.NewLine}{failStderr}";
                    _logger.Error($"Échec normalisation du plan #{i + 1} '{clip.Media.Path}' (code {failCode}) : {failStderr}");
                    return new ExportResult(
                        ExportOutcome.Failed,
                        userError,
                        technicalDetails,
                        null,
                        encoderToUse,
                        stopwatch.Elapsed);
                }

                double chunkVideoDur = File.Exists(_ffprobePath)
                    ? await ProbeVideoDurationAsync(chunkPath, 30.0, ct).ConfigureAwait(false)
                    : 0.0;
                if (chunkVideoDur <= 0.0)
                {
                    chunkVideoDur = Math.Max(0.05, clip.Duration.TotalSeconds);
                }

                if (anyAudio && File.Exists(_ffprobePath))
                {
                    double actualAudioDur = await ProbeAudioDurationAsync(chunkPath, ct).ConfigureAwait(false);
                    if (actualAudioDur <= 0.01 || (chunkVideoDur > 0.40 && actualAudioDur < chunkVideoDur - 0.35))
                    {
                        _logger.Warn(
                            $"Audio absent ou tronqué sur le segment normalisé #{i + 1} ({actualAudioDur:F2} s vs {chunkVideoDur:F2} s). Remplacement par du silence.");
                        string fixedChunkPath = Path.Combine(tempDir, $"chunk_{i:D4}_sil.mov");
                        List<string> silArgs = FfmpegArgsBuilder.BuildCompilationAudioSilentReplaceArgs(
                            chunkPath,
                            chunkVideoDur,
                            fixedChunkPath);
                        (int silCode, string silStderr) = await RunSimpleFfmpegAsync(silArgs, ct).ConfigureAwait(false);
                        if (silCode == 0 && ExportService.TryGetNonEmptyFileLength(fixedChunkPath, out _))
                        {
                            File.Move(fixedChunkPath, chunkPath, overwrite: true);
                        }
                        else
                        {
                            _logger.Warn($"Remplacement audio silence échoué sur #{i + 1} : {silStderr}");
                        }
                    }
                }

                stagedChunks.Add(chunkPath);
                totalVideoDurationSec += chunkVideoDur;
                completedSec += clipWeight;
                progress.Report(new ExportProgress(job.JobId, Math.Clamp((completedSec / totalWeightSec) * 0.90, 0.0, 0.90), stopwatch.Elapsed));
            }

            ct.ThrowIfCancellationRequested();

            string listPath = Path.Combine(tempDir, "staged_concat.txt");
            await WriteFfconcatPathsOnlyAsync(listPath, stagedChunks, ct).ConfigureAwait(false);

            List<string> concatArgs = FfmpegArgsBuilder.BuildStagedMovConcatArgs(listPath, anyAudio, partPath);
            string concatCmd = FormatCommandLine(concatArgs);
            double totalConcatUs = Math.Max(1.0, totalVideoDurationSec * 1_000_000.0);

            var concatProgress = new Progress<ExportProgress>(p =>
            {
                double combined = Math.Clamp(0.90 + (p.Fraction * 0.10), 0.90, 1.0);
                progress.Report(new ExportProgress(job.JobId, combined, stopwatch.Elapsed));
            });

            (int exitCode, string stderrTail) = await RunFfmpegWithProgressAsync(
                concatArgs,
                job.JobId,
                totalConcatUs,
                belowNormalPriority: false,
                stopwatch,
                concatProgress,
                ct).ConfigureAwait(false);

            stopwatch.Stop();

            if (exitCode == 0 && ExportService.TryGetNonEmptyFileLength(partPath, out long partSize))
            {
                try
                {
                    await MoveFileWithRetriesAsync(partPath, job.OutputPath, _logger).ConfigureAwait(false);
                    progress.Report(new ExportProgress(job.JobId, 1.0, stopwatch.Elapsed));

                    _logger.Info(
                        $"Compilation normalisée réussie : {job.OutputPath} | Encodeur={encoderToUse} | Plans={job.Clips.Count} | Durée={stopwatch.Elapsed.TotalSeconds:F2} s | Taille={partSize} octets");

                    return new ExportResult(
                        ExportOutcome.Success,
                        null,
                        null,
                        job.OutputPath,
                        encoderToUse,
                        stopwatch.Elapsed);
                }
                catch (Exception ex)
                {
                    await ExportService.DeleteFileWithRetriesAsync(partPath, _logger).ConfigureAwait(false);
                    _logger.Error($"Impossible de finaliser la compilation '{job.OutputPath}'", ex);
                    string message = ex is UnauthorizedAccessException
                        ? "Accès refusé au dossier ou au fichier de sortie"
                        : "Impossible d'écrire le fichier de compilation final";
                    return new ExportResult(
                        ExportOutcome.Failed,
                        message,
                        ex.ToString(),
                        null,
                        encoderToUse,
                        stopwatch.Elapsed);
                }
            }

            await ExportService.DeleteFileWithRetriesAsync(partPath, _logger).ConfigureAwait(false);
            string concatUserError = ExportService.TranslateStderrToFrench(stderrTail, exitCode, ExportMode.Precise);
            string concatTechDetails = $"Commande : ffmpeg {concatCmd}{Environment.NewLine}Code de sortie : {exitCode}{Environment.NewLine}{stderrTail}";
            _logger.Error($"Échec assemblage final compilation '{job.OutputPath}' (code {exitCode}) : {stderrTail}");

            return new ExportResult(
                ExportOutcome.Failed,
                concatUserError,
                concatTechDetails,
                null,
                encoderToUse,
                stopwatch.Elapsed);
        }
        catch (OperationCanceledException)
        {
            stopwatch.Stop();
            await ExportService.DeleteFileWithRetriesAsync(partPath, _logger).ConfigureAwait(false);
            _logger.Info($"Compilation annulée : {job.OutputPath}");
            return new ExportResult(ExportOutcome.Cancelled, "Export annulé", null, null, encoderToUse, stopwatch.Elapsed);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            await ExportService.DeleteFileWithRetriesAsync(partPath, _logger).ConfigureAwait(false);
            _logger.Error($"Erreur d'exécution FFmpeg lors de la compilation '{job.OutputPath}'", ex);
            return new ExportResult(
                ExportOutcome.Failed,
                "Impossible de lancer le processus FFmpeg.",
                ex.ToString(),
                null,
                encoderToUse,
                stopwatch.Elapsed);
        }
        finally
        {
            TryDeleteDirectoryRecursive(tempDir);
        }
    }

    private async Task<(bool Ok, string? FpsSyncArg, int ExitCode, string CommandLine, string StderrTail)> NormalizeSingleStagedChunkAsync(
        CompilationClip clip,
        Guid jobId,
        int targetW,
        int targetH,
        string fpsText,
        bool outputHasAudio,
        bool forceScale,
        EncoderKind encoder,
        int crf,
        bool allowCpuFallback,
        string chunkPath,
        string? initialFpsSyncArg,
        Stopwatch stopwatch,
        double chunkStartFraction,
        double chunkSpanFraction,
        IProgress<ExportProgress> progress,
        CancellationToken ct)
    {
        string? fpsSyncArg = initialFpsSyncArg;
        double chunkDurationUs = Math.Max(1.0, clip.Duration.TotalSeconds * 1_000_000.0);
        var chunkProgress = new Progress<ExportProgress>(p =>
        {
            double overall = Math.Clamp(chunkStartFraction + (p.Fraction * chunkSpanFraction), 0.0, 0.90);
            progress.Report(new ExportProgress(jobId, overall, stopwatch.Elapsed));
        });

        async Task<(int ExitCode, string Cmd, string Stderr)> RunAttemptAsync(bool useClipAudio, bool ignoreInputErrors)
        {
            while (true)
            {
                await ExportService.DeleteFileWithRetriesAsync(chunkPath, _logger).ConfigureAwait(false);
                List<string> args = FfmpegArgsBuilder.BuildCompilationChunkNormalizeArgs(
                    clip,
                    targetW,
                    targetH,
                    fpsText,
                    outputHasAudio,
                    useClipAudio,
                    forceScale,
                    ignoreInputErrors,
                    encoder,
                    crf,
                    chunkPath,
                    fpsSyncArg);
                string cmd = FormatCommandLine(args);

                (int code, string stderr) = await RunFfmpegWithProgressAsync(
                    args,
                    jobId,
                    chunkDurationUs,
                    belowNormalPriority: encoder == EncoderKind.Cpu,
                    stopwatch,
                    chunkProgress,
                    ct).ConfigureAwait(false);

                if (code != 0 && !ct.IsCancellationRequested)
                {
                    if (fpsSyncArg == "-fps_mode" && IsFpsModeUnsupported(stderr))
                    {
                        fpsSyncArg = "-vsync";
                        continue;
                    }

                    if (fpsSyncArg == "-vsync" && IsVsyncUnsupported(stderr))
                    {
                        fpsSyncArg = null;
                        continue;
                    }
                }

                return (code, cmd, stderr);
            }
        }

        bool tryAudio = outputHasAudio && clip.Media.HasAudio;
        (int exitCode, string cmdLine, string stderrTail) = await RunAttemptAsync(tryAudio, ignoreInputErrors: false).ConfigureAwait(false);

        if (exitCode == 0 && ExportService.TryGetNonEmptyFileLength(chunkPath, out _))
        {
            return (true, fpsSyncArg, 0, cmdLine, stderrTail);
        }

        if (ct.IsCancellationRequested)
        {
            return (false, fpsSyncArg, exitCode, cmdLine, stderrTail);
        }

        if (allowCpuFallback && encoder != EncoderKind.Cpu && IsLikelyEncoderFailure(stderrTail))
        {
            return (false, fpsSyncArg, exitCode, cmdLine, stderrTail);
        }

        _logger.Warn($"Nouvelle tentative tolérante aux erreurs pour '{Path.GetFileName(clip.Media.Path)}' : {stderrTail}");
        (exitCode, cmdLine, stderrTail) = await RunAttemptAsync(tryAudio, ignoreInputErrors: true).ConfigureAwait(false);

        if (exitCode == 0 && ExportService.TryGetNonEmptyFileLength(chunkPath, out _))
        {
            return (true, fpsSyncArg, 0, cmdLine, stderrTail);
        }

        if (tryAudio && !ct.IsCancellationRequested)
        {
            _logger.Warn($"Nouvelle tentative sans la piste audio source pour '{Path.GetFileName(clip.Media.Path)}' (remplacement par silence) : {stderrTail}");
            (exitCode, cmdLine, stderrTail) = await RunAttemptAsync(useClipAudio: false, ignoreInputErrors: true).ConfigureAwait(false);
            if (exitCode == 0 && ExportService.TryGetNonEmptyFileLength(chunkPath, out _))
            {
                return (true, fpsSyncArg, 0, cmdLine, stderrTail);
            }
        }

        return (false, fpsSyncArg, exitCode, cmdLine, stderrTail);
    }

    private async Task<Dictionary<string, ClipStreamSignature?>> ProbeDistinctClipsAsync(
        IReadOnlyList<CompilationClip> clips,
        CancellationToken ct)
    {
        var result = new Dictionary<string, ClipStreamSignature?>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < clips.Count; i++)
        {
            string path = clips[i].Media.Path;
            if (!result.ContainsKey(path))
            {
                result[path] = await ProbeClipSignatureAsync(path, ct).ConfigureAwait(false);
            }
        }

        return result;
    }

    private async Task<ClipStreamSignature?> ProbeClipSignatureAsync(string path, CancellationToken ct)
    {
        try
        {
            BufferedCommandResult res = await Cli.Wrap(_ffprobePath)
                .WithArguments(["-v", "error", "-show_streams", "-of", "json", path])
                .WithValidation(CommandResultValidation.None)
                .ExecuteBufferedAsync(Encoding.UTF8, Encoding.UTF8, ct, CancellationToken.None)
                .ConfigureAwait(false);

            if (res.ExitCode != 0 || string.IsNullOrWhiteSpace(res.StandardOutput))
            {
                return null;
            }

            using JsonDocument doc = JsonDocument.Parse(res.StandardOutput);
            if (!doc.RootElement.TryGetProperty("streams", out JsonElement streams)
                || streams.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            JsonElement? videoStream = null;
            JsonElement? audioStream = null;
            foreach (JsonElement stream in streams.EnumerateArray())
            {
                string? codecType = GetStringProperty(stream, "codec_type");
                if (codecType == "video" && videoStream is null)
                {
                    videoStream = stream;
                }
                else if (codecType == "audio" && audioStream is null)
                {
                    audioStream = stream;
                }
            }

            if (videoStream is null)
            {
                return null;
            }

            JsonElement vs = videoStream.Value;
            string codecName = NormalizeToken(GetStringProperty(vs, "codec_name"));
            string profile = NormalizeToken(GetStringProperty(vs, "profile"));
            int codedWidth = GetIntProperty(vs, "width");
            int codedHeight = GetIntProperty(vs, "height");
            int rotation = NormalizeRotationDegrees(GetStreamRotationDegrees(vs));
            string pixFmt = NormalizeToken(GetStringProperty(vs, "pix_fmt"));
            string sar = NormalizeSar(GetStringProperty(vs, "sample_aspect_ratio"));
            string fieldOrder = NormalizeFieldOrder(GetStringProperty(vs, "field_order"));
            string colorSpace = NormalizeColorTag(GetStringProperty(vs, "color_space"));
            string colorPrimaries = NormalizeColorTag(GetStringProperty(vs, "color_primaries"));
            string colorTransfer = NormalizeColorTag(GetStringProperty(vs, "color_transfer"));
            int hasBFrames = GetOptionalIntProperty(vs, "has_b_frames");
            int refs = GetOptionalIntProperty(vs, "refs");

            double avgFps = ParseFractionString(GetStringProperty(vs, "avg_frame_rate"));
            double rFps = ParseFractionString(GetStringProperty(vs, "r_frame_rate"));
            double effectiveFps = avgFps > 0.0 ? avgFps : rFps;
            bool isLikelyVariableFps = avgFps > 0.0 && rFps > 0.0
                && Math.Abs(avgFps - rFps) / Math.Max(avgFps, rFps) > 0.03;

            int timeBaseDen = ParseTimeBaseDenominator(GetStringProperty(vs, "time_base"));

            bool hasAudio = audioStream is not null;
            string audioCodec = audioStream is not null ? NormalizeToken(GetStringProperty(audioStream.Value, "codec_name")) : string.Empty;
            int audioSampleRate = audioStream is not null ? GetIntProperty(audioStream.Value, "sample_rate") : 0;
            int audioChannels = audioStream is not null ? GetIntProperty(audioStream.Value, "channels") : 0;

            return new ClipStreamSignature(
                CodecName: codecName,
                Profile: profile,
                CodedWidth: codedWidth,
                CodedHeight: codedHeight,
                RotationDegrees: rotation,
                PixFmt: pixFmt,
                SampleAspectRatio: sar,
                FieldOrder: fieldOrder,
                ColorSpace: colorSpace,
                ColorPrimaries: colorPrimaries,
                ColorTransfer: colorTransfer,
                HasBFrames: hasBFrames,
                Refs: refs,
                Fps: effectiveFps,
                IsLikelyVariableFps: isLikelyVariableFps,
                TimeBaseDen: timeBaseDen,
                HasAudio: hasAudio,
                AudioCodec: audioCodec,
                AudioSampleRate: audioSampleRate,
                AudioChannels: audioChannels);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warn($"Impossible d'analyser les flux de '{path}' pour la compilation sans perte : {ex.Message}");
            return null;
        }
    }

    private static CompatibilityDecision EvaluateCompatibility(
        IReadOnlyList<CompilationClip> clips,
        IReadOnlyDictionary<string, ClipStreamSignature?> signatures)
    {
        ClipStreamSignature? first = null;
        int? commonMp4Timescale = null;
        bool hasMkvMillisecondTimebase = false;
        bool anyAudio = false;
        bool allHaveAudio = true;

        for (int i = 0; i < clips.Count; i++)
        {
            string path = clips[i].Media.Path;
            if (!signatures.TryGetValue(path, out ClipStreamSignature? sig) || sig is null)
            {
                return CompatibilityDecision.Incompatible("analyse ffprobe incomplète");
            }

            if (sig.CodedWidth <= 0 || sig.CodedHeight <= 0 || sig.Fps <= 0.0 || string.IsNullOrEmpty(sig.CodecName))
            {
                return CompatibilityDecision.Incompatible("métadonnées vidéo manquantes");
            }

            if (!Mp4CompatibleVideoCodecs.Contains(sig.CodecName))
            {
                return CompatibilityDecision.Incompatible($"codec vidéo '{sig.CodecName}' non copiable directement en MP4");
            }

            if (sig.IsLikelyVariableFps)
            {
                return CompatibilityDecision.Incompatible("fréquence d'images variable (VFR) détectée");
            }

            if (first is null)
            {
                first = sig;
            }
            else
            {
                if (!string.Equals(sig.CodecName, first.CodecName, StringComparison.Ordinal))
                {
                    return CompatibilityDecision.Incompatible("codecs vidéo différents");
                }

                if (sig.CodedWidth != first.CodedWidth || sig.CodedHeight != first.CodedHeight)
                {
                    return CompatibilityDecision.Incompatible("résolutions différentes");
                }

                if (sig.RotationDegrees != first.RotationDegrees)
                {
                    return CompatibilityDecision.Incompatible("orientations vidéo différentes");
                }

                if (!string.Equals(sig.PixFmt, first.PixFmt, StringComparison.Ordinal))
                {
                    return CompatibilityDecision.Incompatible("formats de pixels différents");
                }

                if (!string.Equals(sig.Profile, first.Profile, StringComparison.Ordinal))
                {
                    return CompatibilityDecision.Incompatible("profils d'encodage différents");
                }

                if (!string.Equals(sig.SampleAspectRatio, first.SampleAspectRatio, StringComparison.Ordinal))
                {
                    return CompatibilityDecision.Incompatible("ratios de pixels (SAR) différents");
                }

                if (!string.Equals(sig.FieldOrder, first.FieldOrder, StringComparison.Ordinal))
                {
                    return CompatibilityDecision.Incompatible("entrelacements différents");
                }

                if (!AreOptionalColorTagsCompatible(sig.ColorSpace, first.ColorSpace)
                    || !AreOptionalColorTagsCompatible(sig.ColorPrimaries, first.ColorPrimaries)
                    || !AreOptionalColorTagsCompatible(sig.ColorTransfer, first.ColorTransfer))
                {
                    return CompatibilityDecision.Incompatible("espaces colorimétriques différents");
                }

                if (sig.HasBFrames >= 0 && first.HasBFrames >= 0 && sig.HasBFrames != first.HasBFrames)
                {
                    return CompatibilityDecision.Incompatible("structure B-frames différente");
                }

                if (sig.Refs > 0 && first.Refs > 0 && sig.Refs != first.Refs)
                {
                    return CompatibilityDecision.Incompatible("nombre d'images de référence différent");
                }

                double maxFps = Math.Max(sig.Fps, first.Fps);
                if (Math.Abs(sig.Fps - first.Fps) / maxFps > 0.005)
                {
                    return CompatibilityDecision.Incompatible("fréquences d'images (FPS) différentes");
                }
            }

            if (sig.TimeBaseDen == 1000)
            {
                hasMkvMillisecondTimebase = true;
            }
            else if (sig.TimeBaseDen >= 10000)
            {
                if (commonMp4Timescale is null)
                {
                    commonMp4Timescale = sig.TimeBaseDen;
                }
                else if (commonMp4Timescale.Value != sig.TimeBaseDen)
                {
                    return CompatibilityDecision.Incompatible("bases temporelles vidéo différentes");
                }
            }
            else
            {
                return CompatibilityDecision.Incompatible("base temporelle vidéo non standard");
            }

            if (sig.HasAudio)
            {
                anyAudio = true;
            }
            else
            {
                allHaveAudio = false;
            }
        }

        int resolvedTimescale = commonMp4Timescale ?? (hasMkvMillisecondTimebase ? 90000 : 90000);

        bool canCopyAudioDirect = !anyAudio;
        if (anyAudio && allHaveAudio && first is not null)
        {
            canCopyAudioDirect = Mp4CompatibleAudioCodecs.Contains(first.AudioCodec)
                && first.AudioSampleRate > 0
                && first.AudioChannels > 0;

            if (canCopyAudioDirect)
            {
                for (int i = 1; i < clips.Count; i++)
                {
                    ClipStreamSignature sig = signatures[clips[i].Media.Path]!;
                    if (!string.Equals(sig.AudioCodec, first.AudioCodec, StringComparison.Ordinal)
                        || sig.AudioSampleRate != first.AudioSampleRate
                        || sig.AudioChannels != first.AudioChannels)
                    {
                        canCopyAudioDirect = false;
                        break;
                    }
                }
            }
        }

        return new CompatibilityDecision(
            CanCopyVideo: true,
            AnyClipHasAudio: anyAudio,
            CanCopyAudioDirect: canCopyAudioDirect,
            VideoTimescale: resolvedTimescale,
            Reason: "compatible");
    }

    private static bool AreOptionalColorTagsCompatible(string a, string b)
    {
        return string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b) || string.Equals(a, b, StringComparison.Ordinal);
    }

    private static bool AreAllClipsFullDuration(IReadOnlyList<CompilationClip> clips)
    {
        for (int i = 0; i < clips.Count; i++)
        {
            CompilationClip clip = clips[i];
            if (clip.Media.Duration <= TimeSpan.Zero
                || clip.Start > TimeSpan.FromMilliseconds(1)
                || clip.End < clip.Media.Duration - TimeSpan.FromMilliseconds(50))
            {
                return false;
            }
        }

        return true;
    }

    private async Task<(int ExitCode, string StderrTail)> RunSimpleFfmpegAsync(List<string> args, CancellationToken ct)
    {
        var stderrLines = new Queue<string>(MaxStderrLines + 1);
        object stderrLock = new();

        void OnStderr(string line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                return;
            }

            lock (stderrLock)
            {
                if (stderrLines.Count >= MaxStderrLines)
                {
                    stderrLines.Dequeue();
                }

                stderrLines.Enqueue(line);
            }
        }

        CommandResult result = await Cli.Wrap(_ffmpegPath)
            .WithArguments(args)
            .WithValidation(CommandResultValidation.None)
            .WithStandardErrorPipe(PipeTarget.ToDelegate(OnStderr))
            .ExecuteAsync(ct, CancellationToken.None)
            .ConfigureAwait(false);

        string tail;
        lock (stderrLock)
        {
            tail = string.Join(Environment.NewLine, stderrLines);
        }

        return (result.ExitCode, tail);
    }

    private async Task<(int ExitCode, string StderrTail)> RunFfmpegWithProgressAsync(
        List<string> args,
        Guid jobId,
        double totalDurationUs,
        bool belowNormalPriority,
        Stopwatch stopwatch,
        IProgress<ExportProgress> progress,
        CancellationToken ct)
    {
        var stderrLines = new Queue<string>(MaxStderrLines + 1);
        double lastReportedFraction = -1.0;
        long lastReportTick = Environment.TickCount64;
        int exitCode = -1;

        Command command = Cli.Wrap(_ffmpegPath)
            .WithArguments(args)
            .WithValidation(CommandResultValidation.None);

        await foreach (CommandEvent cmdEvent in command.ListenAsync(
            Encoding.UTF8,
            Encoding.UTF8,
            ct,
            CancellationToken.None).ConfigureAwait(false))
        {
            switch (cmdEvent)
            {
                case StartedCommandEvent started:
                    if (belowNormalPriority)
                    {
                        ExportService.TrySetBelowNormalPriority(started.ProcessId);
                    }
                    break;

                case StandardOutputCommandEvent stdOut:
                    ExportService.HandleProgressLine(
                        stdOut.Text,
                        jobId,
                        totalDurationUs,
                        stopwatch,
                        progress,
                        ref lastReportedFraction,
                        ref lastReportTick);
                    break;

                case StandardErrorCommandEvent stdErr:
                    if (!string.IsNullOrWhiteSpace(stdErr.Text))
                    {
                        if (stderrLines.Count >= MaxStderrLines)
                        {
                            stderrLines.Dequeue();
                        }

                        stderrLines.Enqueue(stdErr.Text);
                    }
                    break;

                case ExitedCommandEvent exited:
                    exitCode = exited.ExitCode;
                    break;
            }
        }

        return (exitCode, string.Join(Environment.NewLine, stderrLines));
    }

    private async Task<double> ProbeVideoDurationAsync(string chunkPath, double fallbackFps, CancellationToken ct)
    {
        try
        {
            BufferedCommandResult res = await Cli.Wrap(_ffprobePath)
                .WithArguments([
                    "-v", "error",
                    "-count_packets",
                    "-select_streams", "v:0",
                    "-show_entries", "format=duration:stream=duration,nb_read_packets,avg_frame_rate,r_frame_rate",
                    "-of", "json",
                    chunkPath
                ])
                .WithValidation(CommandResultValidation.None)
                .ExecuteBufferedAsync(Encoding.UTF8, Encoding.UTF8, ct, CancellationToken.None)
                .ConfigureAwait(false);

            if (res.ExitCode != 0 || string.IsNullOrWhiteSpace(res.StandardOutput))
            {
                return 0.0;
            }

            using JsonDocument doc = JsonDocument.Parse(res.StandardOutput);
            JsonElement root = doc.RootElement;

            if (root.TryGetProperty("streams", out JsonElement streams)
                && streams.ValueKind == JsonValueKind.Array
                && streams.GetArrayLength() > 0)
            {
                JsonElement stream = streams[0];
                double streamDur = ParsePositiveDoubleProperty(stream, "duration");
                if (streamDur > 0.0)
                {
                    return streamDur;
                }

                double packetCount = ParsePositiveDoubleProperty(stream, "nb_read_packets");
                if (packetCount > 0.0)
                {
                    double fps = ParseFractionString(GetStringProperty(stream, "avg_frame_rate"));
                    if (fps <= 0.0)
                    {
                        fps = ParseFractionString(GetStringProperty(stream, "r_frame_rate"));
                    }
                    if (fps <= 0.0)
                    {
                        fps = fallbackFps > 0.0 ? fallbackFps : 30.0;
                    }

                    return packetCount / fps;
                }
            }

            if (root.TryGetProperty("format", out JsonElement format))
            {
                double formatDur = ParsePositiveDoubleProperty(format, "duration");
                if (formatDur > 0.0)
                {
                    return formatDur;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warn($"Impossible de mesurer la durée exacte du segment vidéo '{chunkPath}' : {ex.Message}");
        }

        return 0.0;
    }

    private async Task<double> ProbeAudioDurationAsync(string chunkPath, CancellationToken ct)
    {
        try
        {
            BufferedCommandResult res = await Cli.Wrap(_ffprobePath)
                .WithArguments([
                    "-v", "error",
                    "-count_packets",
                    "-select_streams", "a:0",
                    "-show_entries", "format=duration:stream=duration,nb_read_packets",
                    "-of", "json",
                    chunkPath
                ])
                .WithValidation(CommandResultValidation.None)
                .ExecuteBufferedAsync(Encoding.UTF8, Encoding.UTF8, ct, CancellationToken.None)
                .ConfigureAwait(false);

            if (res.ExitCode != 0 || string.IsNullOrWhiteSpace(res.StandardOutput))
            {
                return 0.0;
            }

            using JsonDocument doc = JsonDocument.Parse(res.StandardOutput);
            JsonElement root = doc.RootElement;

            if (!root.TryGetProperty("streams", out JsonElement streams)
                || streams.ValueKind != JsonValueKind.Array
                || streams.GetArrayLength() == 0)
            {
                return 0.0;
            }

            JsonElement stream = streams[0];
            double readPackets = ParsePositiveDoubleProperty(stream, "nb_read_packets");
            if (stream.TryGetProperty("nb_read_packets", out _) && readPackets <= 0.0)
            {
                return 0.0;
            }

            double streamDur = ParsePositiveDoubleProperty(stream, "duration");
            if (streamDur > 0.0)
            {
                return streamDur;
            }

            if (root.TryGetProperty("format", out JsonElement format))
            {
                return ParsePositiveDoubleProperty(format, "duration");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Ignorer si la sonde audio échoue.
        }

        return 0.0;
    }

    private static async Task WriteFfconcatFileAsync(
        string listPath,
        IReadOnlyList<(string Path, double DurationSec)> entries,
        CancellationToken ct)
    {
        var sb = new StringBuilder(entries.Count * 96 + 24);
        sb.AppendLine("ffconcat version 1.0");
        for (int i = 0; i < entries.Count; i++)
        {
            string escapedPath = entries[i].Path
                .Replace('\\', '/')
                .Replace("'", "'\\''", StringComparison.Ordinal);
            string dur = Math.Max(0.01, entries[i].DurationSec).ToString("0.######", CultureInfo.InvariantCulture);
            sb.Append("file '").Append(escapedPath).AppendLine("'");
            sb.Append("duration ").AppendLine(dur);
        }

        await File.WriteAllTextAsync(listPath, sb.ToString(), Utf8NoBom, ct).ConfigureAwait(false);
    }

    private static async Task WriteFfconcatPathsOnlyAsync(
        string listPath,
        IReadOnlyList<string> paths,
        CancellationToken ct)
    {
        var sb = new StringBuilder(paths.Count * 80 + 24);
        sb.AppendLine("ffconcat version 1.0");
        for (int i = 0; i < paths.Count; i++)
        {
            string escapedPath = paths[i]
                .Replace('\\', '/')
                .Replace("'", "'\\''", StringComparison.Ordinal);
            sb.Append("file '").Append(escapedPath).AppendLine("'");
        }

        await File.WriteAllTextAsync(listPath, sb.ToString(), Utf8NoBom, ct).ConfigureAwait(false);
    }

    private static (CompilationExportJob? SanitizedJob, ExportResult? Error) SanitizeJobClips(CompilationExportJob job)
    {
        var sanitizedClips = new List<CompilationClip>(job.Clips.Count);
        for (int i = 0; i < job.Clips.Count; i++)
        {
            CompilationClip raw = job.Clips[i];
            if (string.IsNullOrWhiteSpace(raw.Media.Path) || !File.Exists(raw.Media.Path))
            {
                string missingName = Path.GetFileName(raw.Media.Path);
                return (null, new ExportResult(
                    ExportOutcome.Failed,
                    $"Fichier source introuvable : {missingName}",
                    raw.Media.Path,
                    null,
                    null,
                    TimeSpan.Zero));
            }

            TimeSpan start = raw.Start < TimeSpan.Zero ? TimeSpan.Zero : raw.Start;
            TimeSpan end = raw.End;
            if (raw.Media.Duration > TimeSpan.Zero && end > raw.Media.Duration)
            {
                end = raw.Media.Duration;
            }

            if (end - start < TimeSpan.FromMilliseconds(40))
            {
                continue;
            }

            sanitizedClips.Add(raw with { Start = start, End = end });
        }

        if (sanitizedClips.Count == 0)
        {
            return (null, new ExportResult(
                ExportOutcome.Failed,
                "Les segments sélectionnés sont trop courts ou hors de la durée de la vidéo.",
                null,
                null,
                null,
                TimeSpan.Zero));
        }

        return (job with { Clips = sanitizedClips }, null);
    }

    private static async Task MoveFileWithRetriesAsync(string partPath, string destinationPath, IAppLogger logger)
    {
        string? parentDir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        const int maxAttempts = 10;
        const int retryDelayMs = 150;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                File.Move(partPath, destinationPath, overwrite: true);
                return;
            }
            catch (IOException ex) when (attempt < maxAttempts - 1)
            {
                logger.Warn($"Nouvelle tentative de déplacement vers '{destinationPath}' ({attempt + 1}/{maxAttempts}) : {ex.Message}");
                await Task.Delay(retryDelayMs, CancellationToken.None).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException ex) when (attempt < maxAttempts - 1)
            {
                logger.Warn($"Nouvelle tentative d'accès vers '{destinationPath}' ({attempt + 1}/{maxAttempts}) : {ex.Message}");
                await Task.Delay(retryDelayMs, CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private static bool IsFilterScriptFlagUnsupported(string stderr)
    {
        return stderr.Contains("Unrecognized option '/filter_complex'", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("Option '/filter_complex' not found", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFpsModeUnsupported(string stderr)
    {
        return stderr.Contains("Unrecognized option 'fps_mode'", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("Option 'fps_mode' not found", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsVsyncUnsupported(string stderr)
    {
        return stderr.Contains("Unrecognized option 'vsync'", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("Option 'vsync' not found", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsLikelyEncoderFailure(string stderr)
    {
        return stderr.Contains("h264_nvenc", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("h264_qsv", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("h264_amf", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("Cannot load", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("OpenEncodeSession", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("No capable devices found", StringComparison.OrdinalIgnoreCase)
            || stderr.Contains("Error initializing output stream", StringComparison.OrdinalIgnoreCase);
    }

    private static string? GetStringProperty(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out JsonElement prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
    }

    private static int GetIntProperty(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out JsonElement prop))
        {
            return 0;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.Number when prop.TryGetInt32(out int val) => val,
            JsonValueKind.String when int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) => parsed,
            _ => 0
        };
    }

    private static int GetOptionalIntProperty(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out JsonElement prop))
        {
            return -1;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.Number when prop.TryGetInt32(out int val) => val,
            JsonValueKind.String when int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) => parsed,
            _ => -1
        };
    }

    private static double ParsePositiveDoubleProperty(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out JsonElement prop))
        {
            return 0.0;
        }

        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out double numVal))
        {
            return double.IsFinite(numVal) && numVal > 0.0 ? numVal : 0.0;
        }

        if (prop.ValueKind == JsonValueKind.String
            && double.TryParse(prop.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double strVal)
            && double.IsFinite(strVal)
            && strVal > 0.0)
        {
            return strVal;
        }

        return 0.0;
    }

    private static double ParseFractionString(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return 0.0;
        }

        int slash = raw.IndexOf('/');
        if (slash > 0)
        {
            if (double.TryParse(raw.AsSpan(0, slash), NumberStyles.Float, CultureInfo.InvariantCulture, out double num)
                && double.TryParse(raw.AsSpan(slash + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out double den)
                && den > 0.0)
            {
                return num / den;
            }

            return 0.0;
        }

        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double val) && val > 0.0
            ? val
            : 0.0;
    }

    private static int ParseTimeBaseDenominator(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return 0;
        }

        int slash = raw.IndexOf('/');
        if (slash <= 0 || slash >= raw.Length - 1)
        {
            return 0;
        }

        if (int.TryParse(raw.AsSpan(0, slash), NumberStyles.Integer, CultureInfo.InvariantCulture, out int num)
            && int.TryParse(raw.AsSpan(slash + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int den)
            && num == 1
            && den > 0)
        {
            return den;
        }

        return 0;
    }

    private static int GetStreamRotationDegrees(JsonElement videoStream)
    {
        if (videoStream.TryGetProperty("side_data_list", out JsonElement sideDataList)
            && sideDataList.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in sideDataList.EnumerateArray())
            {
                if (!item.TryGetProperty("rotation", out JsonElement prop))
                {
                    continue;
                }

                double val = prop.ValueKind switch
                {
                    JsonValueKind.Number when prop.TryGetDouble(out double d) => d,
                    JsonValueKind.String when double.TryParse(prop.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) => parsed,
                    _ => 0.0
                };

                if (double.IsFinite(val) && Math.Abs(val) > 0.1)
                {
                    return (int)Math.Round(val);
                }
            }
        }

        if (videoStream.TryGetProperty("tags", out JsonElement tags)
            && tags.ValueKind == JsonValueKind.Object
            && tags.TryGetProperty("rotate", out JsonElement rotProp))
        {
            double val = rotProp.ValueKind switch
            {
                JsonValueKind.Number when rotProp.TryGetDouble(out double d) => d,
                JsonValueKind.String when double.TryParse(rotProp.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) => parsed,
                _ => 0.0
            };

            if (double.IsFinite(val) && Math.Abs(val) > 0.1)
            {
                return (int)Math.Round(val);
            }
        }

        return 0;
    }

    private static int NormalizeRotationDegrees(int rawDegrees)
    {
        int mod = rawDegrees % 360;
        return mod < 0 ? mod + 360 : mod;
    }

    private static string NormalizeToken(string? raw)
    {
        return string.IsNullOrWhiteSpace(raw) ? string.Empty : raw.Trim().ToLowerInvariant();
    }

    private static string NormalizeSar(string? raw)
    {
        string token = NormalizeToken(raw);
        return string.IsNullOrEmpty(token) || token is "n/a" or "0:1" or "1:1" ? "1:1" : token;
    }

    private static string NormalizeFieldOrder(string? raw)
    {
        string token = NormalizeToken(raw);
        return string.IsNullOrEmpty(token) || token is "unknown" or "progressive" ? "progressive" : token;
    }

    private static string NormalizeColorTag(string? raw)
    {
        string token = NormalizeToken(raw);
        return token is "" or "unknown" or "unspecified" or "reserved" ? string.Empty : token;
    }

    private static string FormatCommandLine(IReadOnlyList<string> args)
    {
        return string.Join(" ", args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
    }

    private static void TryDeleteDirectoryRecursive(string directoryPath)
    {
        try
        {
            if (Directory.Exists(directoryPath))
            {
                Directory.Delete(directoryPath, recursive: true);
            }
        }
        catch
        {
            // Ignorer le nettoyage si un fichier temporaire est encore verrouillé.
        }
    }

    private sealed record ClipStreamSignature(
        string CodecName,
        string Profile,
        int CodedWidth,
        int CodedHeight,
        int RotationDegrees,
        string PixFmt,
        string SampleAspectRatio,
        string FieldOrder,
        string ColorSpace,
        string ColorPrimaries,
        string ColorTransfer,
        int HasBFrames,
        int Refs,
        double Fps,
        bool IsLikelyVariableFps,
        int TimeBaseDen,
        bool HasAudio,
        string AudioCodec,
        int AudioSampleRate,
        int AudioChannels);

    private sealed record CompatibilityDecision(
        bool CanCopyVideo,
        bool AnyClipHasAudio,
        bool CanCopyAudioDirect,
        int? VideoTimescale,
        string Reason)
    {
        public static CompatibilityDecision Incompatible(string reason)
            => new(false, false, false, null, reason);
    }
}

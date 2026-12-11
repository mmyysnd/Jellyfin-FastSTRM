using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Drawing;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace FastSTRM;

internal sealed class ProbeMediaEncoder : IMediaEncoder, IDisposable
{
    internal static readonly AsyncLocal<CancellationToken?> BackgroundProbeToken = new();

    private readonly IMediaEncoder _inner;
    private readonly bool _ownsInner;
    private readonly ILogger<ProbeMediaEncoder> _logger;
    private readonly IList? _processes;
    private readonly Lock? _processLock;
    private readonly PropertyInfo? _processProperty;

    public ProbeMediaEncoder(IMediaEncoder inner, ILogger<ProbeMediaEncoder> logger, bool ownsInner)
    {
        _inner = inner;
        _ownsInner = ownsInner;
        _logger = logger;

        var type = inner.GetType();
        if (type.FullName == "MediaBrowser.MediaEncoding.Encoder.MediaEncoder")
        {
            const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
            _processes = type.GetField("_runningProcesses", privateInstance)?.GetValue(inner) as IList;
            _processLock = type.GetField("_runningProcessesLock", privateInstance)?.GetValue(inner) as Lock;
            _processProperty = type.GetNestedType("ProcessWrapper", BindingFlags.NonPublic)?.GetProperty("Process");
        }

        if (_processes is null || _processLock is null || _processProperty is null)
        {
            _logger.LogWarning("FastSTRM: Encoder process registry unavailable, using Jellyfin's probe cancellation");
        }
    }

    public Task<MediaInfo> GetMediaInfo(MediaInfoRequest request, CancellationToken cancellationToken)
        => BackgroundProbeToken.Value == cancellationToken && _processes is not null
            && _processLock is not null && _processProperty is not null
                ? GetBackgroundMediaInfoAsync(request, cancellationToken)
                : _inner.GetMediaInfo(request, cancellationToken);

    private async Task<MediaInfo> GetBackgroundMediaInfoAsync(MediaInfoRequest request, CancellationToken cancellationToken)
    {
        using var readCts = new CancellationTokenSource();
        Process? process = null;
        Task<MediaInfo> task;
        // Jellyfin registers the process synchronously before its first await. Hold its
        // registry lock only until that call returns, so concurrent probes cannot add an entry here.
        lock (_processLock!)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = _processes!.Count;
            task = _inner.GetMediaInfo(request, readCts.Token);
            if (_processes.Count == count + 1)
            {
                process = _processProperty!.GetValue(_processes[count]) as Process;
            }
        }

        using var registration = cancellationToken.Register(() =>
        {
            // Cancelling the stdout read first can dispose Jellyfin's process handle without stopping ffprobe.
            try
            {
                if (process is { HasExited: false })
                {
                    process.Kill();
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
            {
                _logger.LogDebug(ex, "FastSTRM: Unable to stop the background ffprobe process");
            }
            finally
            {
                readCts.Cancel();
            }
        });

        return await task.ConfigureAwait(false);
    }

    public string EncoderPath => _inner.EncoderPath;
    public string ProbePath => _inner.ProbePath;
    public Version EncoderVersion => _inner.EncoderVersion;
    public bool IsPkeyPauseSupported => _inner.IsPkeyPauseSupported;
    public bool IsVaapiDeviceAmd => _inner.IsVaapiDeviceAmd;
    public bool IsVaapiDeviceInteliHD => _inner.IsVaapiDeviceInteliHD;
    public bool IsVaapiDeviceInteli965 => _inner.IsVaapiDeviceInteli965;
    public bool IsVaapiDeviceSupportVulkanDrmModifier => _inner.IsVaapiDeviceSupportVulkanDrmModifier;
    public bool IsVaapiDeviceSupportVulkanDrmInterop => _inner.IsVaapiDeviceSupportVulkanDrmInterop;
    public bool IsVideoToolboxAv1DecodeAvailable => _inner.IsVideoToolboxAv1DecodeAvailable;
    public bool SupportsEncoder(string encoder) => _inner.SupportsEncoder(encoder);
    public bool SupportsDecoder(string decoder) => _inner.SupportsDecoder(decoder);
    public bool SupportsHwaccel(string hwaccel) => _inner.SupportsHwaccel(hwaccel);
    public bool SupportsFilter(string filter) => _inner.SupportsFilter(filter);
    public bool SupportsFilterWithOption(FilterOptionType option) => _inner.SupportsFilterWithOption(option);
    public bool SupportsBitStreamFilterWithOption(BitStreamFilterOptionType option) => _inner.SupportsBitStreamFilterWithOption(option);
    public bool CanEncodeToAudioCodec(string codec) => _inner.CanEncodeToAudioCodec(codec);
    public bool CanEncodeToSubtitleCodec(string codec) => _inner.CanEncodeToSubtitleCodec(codec);
    public bool CanExtractSubtitles(string codec) => _inner.CanExtractSubtitles(codec);
    public bool SetFFmpegPath() => _inner.SetFFmpegPath();
    public string GetInputArgument(string inputFile, MediaSourceInfo mediaSource) => _inner.GetInputArgument(inputFile, mediaSource);
    public string GetInputArgument(IReadOnlyList<string> inputFiles, MediaSourceInfo mediaSource) => _inner.GetInputArgument(inputFiles, mediaSource);
    public string GetExternalSubtitleInputArgument(string inputFile) => _inner.GetExternalSubtitleInputArgument(inputFile);
    public string GetTimeParameter(long ticks) => _inner.GetTimeParameter(ticks);
    public Task ConvertImage(string inputPath, string outputPath) => _inner.ConvertImage(inputPath, outputPath);
    public string EscapeSubtitleFilterPath(string path) => _inner.EscapeSubtitleFilterPath(path);
    public IReadOnlyList<string> GetPrimaryPlaylistVobFiles(string path, uint? titleNumber) => _inner.GetPrimaryPlaylistVobFiles(path, titleNumber);
    public IReadOnlyList<string> GetPrimaryPlaylistM2tsFiles(string path) => _inner.GetPrimaryPlaylistM2tsFiles(path);
    public string GetInputPathArgument(EncodingJobInfo state) => _inner.GetInputPathArgument(state);
    public string GetInputPathArgument(string path, MediaSourceInfo mediaSource) => _inner.GetInputPathArgument(path, mediaSource);
    public void GenerateConcatConfig(MediaSourceInfo source, string concatFilePath) => _inner.GenerateConcatConfig(source, concatFilePath);

    public Task<string> ExtractAudioImage(string path, int? imageStreamIndex, CancellationToken cancellationToken)
        => _inner.ExtractAudioImage(path, imageStreamIndex, cancellationToken);

    public Task<string> ExtractVideoImage(string inputFile, string container, MediaSourceInfo mediaSource,
        MediaStream videoStream, Video3DFormat? threedFormat, TimeSpan? offset, CancellationToken cancellationToken)
        => _inner.ExtractVideoImage(inputFile, container, mediaSource, videoStream, threedFormat, offset, cancellationToken);

    public Task<string> ExtractVideoImage(string inputFile, string container, MediaSourceInfo mediaSource,
        MediaStream imageStream, int? imageStreamIndex, ImageFormat? targetFormat, CancellationToken cancellationToken)
        => _inner.ExtractVideoImage(inputFile, container, mediaSource, imageStream, imageStreamIndex, targetFormat, cancellationToken);

    public Task<string> ExtractVideoImagesOnIntervalAccelerated(string inputFile, string container,
        MediaSourceInfo mediaSource, MediaStream videoStream, int maxWidth, TimeSpan interval, bool allowHwAccel,
        bool enableHwEncoding, int? threads, int? qualityScale,
        ProcessPriorityClass? priority, bool enableKeyFrameOnlyExtraction, EncodingHelper encodingHelper,
        CancellationToken cancellationToken)
        => _inner.ExtractVideoImagesOnIntervalAccelerated(inputFile, container, mediaSource, videoStream, maxWidth,
            interval, allowHwAccel, enableHwEncoding, threads, qualityScale, priority, enableKeyFrameOnlyExtraction,
            encodingHelper, cancellationToken);

    public void Dispose()
    {
        if (_ownsInner && _inner is IDisposable disposable)
        {
            disposable.Dispose();
        }
    }
}

using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;
using SimpleRay.App.Localization;

namespace SimpleRay.App.Services;

/// <summary>Delivers CPU BGRA pixels. A frame's buffer belongs to the scanner until the callback returns.</summary>
public sealed class WebcamQrScanner : IAsyncDisposable
{
    private MediaCapture? _capture;
    private MediaFrameReader? _reader;
    private readonly object _frameGate = new();
    private byte[]? _buffer;
    private TypedEventHandler<MediaFrameReader, MediaFrameArrivedEventArgs>? _handler;

    public event Action<byte[], int, int>? FrameBgra;

    public async Task StartAsync(CancellationToken ct = default)
    {
        var groups = await MediaFrameSourceGroup.FindAllAsync().AsTask(ct);
        var candidates = groups.SelectMany(group => group.SourceInfos
            .Where(s => s.SourceKind == MediaFrameSourceKind.Color &&
                s.MediaStreamType is MediaStreamType.VideoPreview or MediaStreamType.VideoRecord)
            .Select(info => (group, info))).OrderBy(x => x.info.MediaStreamType != MediaStreamType.VideoPreview).ToArray();
        if (candidates.Length == 0) throw new InvalidOperationException(LocalizationManager.Instance["camera.noDevice"]);
        Exception? last = null;
        foreach (var mode in new[] { MediaCaptureSharingMode.SharedReadOnly, MediaCaptureSharingMode.ExclusiveControl })
        foreach (var (group, info) in candidates)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                _capture = new MediaCapture();
                await _capture.InitializeAsync(new MediaCaptureInitializationSettings
                {
                    SourceGroup = group, SharingMode = mode, MemoryPreference = MediaCaptureMemoryPreference.Cpu,
                    StreamingCaptureMode = StreamingCaptureMode.Video
                }).AsTask(ct);
                var source = _capture.FrameSources[info.Id];
                try { _reader = await _capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8).AsTask(ct); }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    _reader = await _capture.CreateFrameReaderAsync(source).AsTask(ct);
                }
                var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnFrame(MediaFrameReader reader, MediaFrameArrivedEventArgs args)
                {
                    if (!Monitor.TryEnter(_frameGate)) return;
                    try
                    {
                        using var frame = reader.TryAcquireLatestFrame();
                        using var bitmap = frame?.VideoMediaFrame?.SoftwareBitmap;
                        if (bitmap is null) return;
                        using var converted = bitmap.BitmapPixelFormat == BitmapPixelFormat.Bgra8
                            ? null : SoftwareBitmap.Convert(bitmap, BitmapPixelFormat.Bgra8);
                        var pixels = converted ?? bitmap;
                        int size = checked(pixels.PixelWidth * pixels.PixelHeight * 4);
                        if (_buffer?.Length != size) _buffer = new byte[size];
                        pixels.CopyToBuffer(_buffer.AsBuffer());
                        FrameBgra?.Invoke(_buffer, pixels.PixelWidth, pixels.PixelHeight);
                        first.TrySetResult();
                    }
                    catch (Exception ex) { first.TrySetException(ex); }
                    finally { Monitor.Exit(_frameGate); }
                }
                _handler = OnFrame;
                _reader.FrameArrived += _handler;
                var status = await _reader.StartAsync().AsTask(ct);
                if (status != MediaFrameReaderStartStatus.Success)
                    throw new InvalidOperationException(status.ToString());
                await first.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                return;
            }
            catch (Exception ex) when (ex is not UnauthorizedAccessException && !ct.IsCancellationRequested)
            {
                last = ex;
                await DisposeAsync();
            }
        }
        throw new InvalidOperationException(last is TimeoutException ? LocalizationManager.Instance["camera.noFrame"]
            : last?.Message ?? LocalizationManager.Instance["camera.noDevice"], last);
    }

    public async ValueTask DisposeAsync()
    {
        var reader = _reader;
        _reader = null;
        if (reader is not null && _handler is not null) reader.FrameArrived -= _handler;
        _handler = null;
        try { if (reader is not null) await reader.StopAsync(); }
        catch (Exception) { /* A disconnected device may already have stopped. */ }
        finally { reader?.Dispose(); _capture?.Dispose(); _capture = null; }
    }
}

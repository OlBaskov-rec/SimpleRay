using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SimpleRay.App.Localization;
using SimpleRay.App.Services;

namespace SimpleRay.App;

[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "WPF owns the window lifetime; the Closed event starts scanner disposal.")]
public partial class WebcamQrWindow : Window
{
    private readonly WebcamQrScanner _scanner = new();
    private WriteableBitmap? _preview;
    private long _lastDecodeTick;
    private volatile bool _done;
    private volatile bool _takingPhoto;
    private readonly CancellationTokenSource _lifetime = new();
    private Task _startup = Task.CompletedTask;

    /// <summary>The decoded share-link text, once a QR with a valid profile is found.</summary>
    public string? Result { get; private set; }

    private readonly string? _testImage;

    public WebcamQrWindow() : this(null) { }

    internal WebcamQrWindow(string? testImage)
    {
        _testImage = testImage;
        InitializeComponent();
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _scanner.FrameBgra += OnFrame;
        try
        {
            if (_testImage is not null)
            {
                using var input = File.OpenRead(_testImage);
                var frame = BitmapDecoder.Create(input, BitmapCreateOptions.None, BitmapCacheOption.OnDemand).Frames[0];
                if ((long)frame.PixelWidth * frame.PixelHeight > 24_000_000)
                    throw new InvalidDataException(LocalizationManager.Instance["import.tooLarge"]);
                var pixels = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
                int stride = checked(pixels.PixelWidth * 4);
                var buffer = new byte[checked(stride * pixels.PixelHeight)];
                pixels.CopyPixels(buffer, stride, 0);
                OnFrame(buffer, pixels.PixelWidth, pixels.PixelHeight);
                return;
            }
            _startup = _scanner.StartAsync(_lifetime.Token);
            await _startup;
        }
        catch (OperationCanceledException) when (_done) { }
        catch (UnauthorizedAccessException)
        {
            StatusText.Text = LocalizationManager.Instance["webcam.noAccess"];
        }
        catch (Exception ex)
        {
            StatusText.Text = LocalizationManager.Instance.Format("webcam.unavailable", ex.Message);
        }
    }

    private void OnFrame(byte[] bgra, int w, int h)
    {
        if (_done || _takingPhoto) return;

        // The scanner reuses this buffer, so it is only valid during this call — consume it
        // synchronously. Invoke (not BeginInvoke) copies the pixels into the WriteableBitmap
        // before we return; on shutdown the dispatcher is gone, so just drop the frame.
        try
        {
            Dispatcher.Invoke(() => UpdatePreview(bgra, w, h));
        }
        catch (System.Threading.Tasks.TaskCanceledException)
        {
            return;
        }
        catch (System.InvalidOperationException)
        {
            return; // dispatcher shutting down
        }

        // Decode is throttled so it doesn't saturate the CPU at frame rate.
        var now = Environment.TickCount64;
        if (now - _lastDecodeTick < 120) return;
        _lastDecodeTick = now;

        var text = QrDecoder.DecodeBgra32(bgra, w, h);
        if (string.IsNullOrWhiteSpace(text)) return;

        // Only accept a QR that actually contains a usable profile.
        if (!PhotoRecognition.IsImportable(text)) return;

        Dispatcher.BeginInvoke(() =>
        {
            if (_done || _takingPhoto) return;
            _done = true;
            Result = text;
            DialogResult = true;
        });
    }

    private void UpdatePreview(byte[] bgra, int w, int h)
    {
        if (_done || _takingPhoto) return;
        if (_preview is null || _preview.PixelWidth != w || _preview.PixelHeight != h)
        {
            _preview = new WriteableBitmap(w, h, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null);
            Preview.Source = _preview;
            PhotoButton.IsEnabled = true;
            StatusText.Text = _testImage is null ? LocalizationManager.Instance["webcam.started"] : Path.GetFileName(_testImage);
        }
        _preview.WritePixels(new Int32Rect(0, 0, w, h), bgra, w * 4, 0);
    }

    private async void TakePhoto_Click(object sender, RoutedEventArgs e)
    {
        if (_preview is null || _done || _takingPhoto) return;
        _takingPhoto = true;
        PhotoButton.IsEnabled = false;
        var loc = LocalizationManager.Instance;
        string? path = null;
        try
        {
            var still = _preview.Clone();
            still.Freeze();
            path = PhotoRecognition.SaveSnapshot(still);
            var qr = QrDecoder.Decode(still);
            if (PhotoRecognition.IsImportable(qr))
            {
                Result = qr;
                DialogResult = true;
                return;
            }
            var text = await PhotoRecognition.ReadTextAsync(still);
            if (_done) return;
            if (!string.IsNullOrWhiteSpace(text))
            {
                var review = new TextInputWindow(loc["camera.review"], loc["camera.reviewHint"], text) { Owner = this };
                review.AllowMultiline();
                if (review.ShowDialog() == true && PhotoRecognition.IsImportable(review.Value))
                {
                    Result = review.Value;
                    DialogResult = true;
                    return;
                }
            }
            StatusText.Text = loc.Format("camera.saved", path);
        }
        catch (Exception ex)
        {
            if (!_done) StatusText.Text = path is null ? loc.Format("camera.saveError", ex.Message)
                : loc.Format("camera.saved", path);
        }
        finally
        {
            _takingPhoto = false;
            if (!_done) PhotoButton.IsEnabled = true;
        }
    }

    private async void OnClosed(object? sender, EventArgs e)
    {
        _done = true;
        _lifetime.Cancel();
        _scanner.FrameBgra -= OnFrame;
        try { await _startup; } catch (Exception) { /* Reported by OnLoaded. */ }
        try { await _scanner.DisposeAsync(); }
        finally { _lifetime.Dispose(); }
    }
}

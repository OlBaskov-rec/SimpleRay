using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using SimpleRay.App.Infrastructure;
using SimpleRay.Core.Profiles;

namespace SimpleRay.App.Services;

internal static class PhotoRecognition
{
    internal static bool IsImportable(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var plan = ImportClassifier.Classify(text);
        return plan.SubscriptionUrls.Count > 0 || plan.HappEncrypted || plan.InvalidIncyLink ||
            (!string.IsNullOrWhiteSpace(plan.ServerText) && SubscriptionParser.Parse(plan.ServerText).Count > 0);
    }

    public static string SaveSnapshot(BitmapSource image, string? appDirectory = null)
    {
        var dir = Path.Combine(appDirectory ?? AppPaths.BaseDir, "screenshots");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"camera-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.png");
        var png = new PngBitmapEncoder();
        png.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        png.Save(output);
        return path;
    }

    // OCR links can contain a misread character; the window lets the user edit them before import.
    public static async Task<string?> ReadTextAsync(BitmapSource source)
    {
        var engine = OcrEngine.TryCreateFromUserProfileLanguages();
        if (engine is null) return null;
        double scale = Math.Min(1d, (double)OcrEngine.MaxImageDimension / Math.Max(source.PixelWidth, source.PixelHeight));
        if (scale < 1d) source = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        var image = new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        int stride = checked(image.PixelWidth * 4);
        var bytes = new byte[checked(stride * image.PixelHeight)];
        image.CopyPixels(bytes, stride, 0);
        using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(bytes.AsBuffer(), BitmapPixelFormat.Bgra8,
            image.PixelWidth, image.PixelHeight, BitmapAlphaMode.Ignore);
        var result = await engine.RecognizeAsync(bitmap);
        return string.Join(Environment.NewLine, result.Lines.Select(l => l.Text)).Trim();
    }
}

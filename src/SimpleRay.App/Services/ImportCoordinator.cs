using System.IO;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Text;
using Microsoft.Win32;
using SimpleRay.App.Localization;

namespace SimpleRay.App.Services;

/// <summary>Outcome of an acquisition step (no parsing): a status plus, when Ok, the raw text.</summary>
public enum ImportStatus
{
    Ok,
    Cancelled,               // user dismissed a dialog — do nothing, no status change
    ClipboardReadFail,
    FileReadFail,            // Detail = exception message
    ImageReadFail,           // Detail = exception message
    QrError,                 // Detail = exception message
    QrNotRecognized,
}

public sealed record ImportOutcome(ImportStatus Status, string? Text = null, string? Detail = null);

/// <summary>
/// Owns the WPF-bound acquisition of import text (clipboard / file / QR image / webcam), split
/// out of the view-model. It only acquires and reports a status; parsing/dedup (ProfileImporter)
/// and merging into the list live in the view-model, keeping this class free of profile state.
/// </summary>
public sealed class ImportCoordinator
{
    private static LocalizationManager L => LocalizationManager.Instance;

    public ImportOutcome FromClipboard()
    {
        try
        {
            return ReadClipboard(Clipboard.GetDataObject());
        }
        catch (Exception) { return new(ImportStatus.ClipboardReadFail); }
    }

    internal static ImportOutcome ReadClipboard(IDataObject? data)
    {
        try
        {
            if (data is null) return new(ImportStatus.Ok, "");
            var text = data.GetData(DataFormats.UnicodeText) as string ?? data.GetData(DataFormats.Text) as string;
            if (PhotoRecognition.IsImportable(text)) return new(ImportStatus.Ok, text);
            if (data.GetData(DataFormats.FileDrop) is string[] { Length: > 0 } paths)
                return ReadFile(paths[0]);
            if (data.GetData("PNG") is Stream png)
            {
                if (png.CanSeek) png.Position = 0;
                return DecodeImage(BitmapDecoder.Create(png, BitmapCreateOptions.None, BitmapCacheOption.OnDemand).Frames[0]);
            }
            if (data.GetData(DataFormats.Bitmap) is BitmapSource bitmap) return DecodeImage(bitmap);
            return new(ImportStatus.Ok, text ?? "");
        }
        catch (Exception) { return new(ImportStatus.ClipboardReadFail); }
    }

    public ImportOutcome FromFile()
    {
        var dlg = new OpenFileDialog
        {
            Title = L["import.file"],
            Filter = "*.txt, *.conf, *.json, QR|*.txt;*.conf;*.json;*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.tif;*.tiff;*.webp|*.*|*.*",
        };
        return dlg.ShowDialog() == true ? ReadFile(dlg.FileName) : new(ImportStatus.Cancelled);
    }

    internal static ImportOutcome ReadFile(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > 32L * 1024 * 1024) return new(ImportStatus.FileReadFail, Detail: L["import.tooLarge"]);
            BitmapDecoder? decoder;
            try { decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.None, BitmapCacheOption.OnDemand); }
            catch (Exception ex) when (ex is NotSupportedException or FileFormatException) { decoder = null; }
            if (decoder is not null) return DecodeImage(decoder.Frames[0]);
            stream.Position = 0;
            using var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
            return new(ImportStatus.Ok, reader.ReadToEnd());
        }
        catch (Exception ex) { return new(ImportStatus.FileReadFail, Detail: ex.Message); }
    }

    internal static ImportOutcome DecodeImage(BitmapSource image)
    {
        if ((long)image.PixelWidth * image.PixelHeight > 24_000_000)
            return new(ImportStatus.ImageReadFail, Detail: L["import.tooLarge"]);
        try
        {
            var text = QrDecoder.Decode(image);
            return string.IsNullOrWhiteSpace(text) ? new(ImportStatus.QrNotRecognized) : new(ImportStatus.Ok, text);
        }
        catch (Exception ex) { return new(ImportStatus.QrError, Detail: ex.Message); }
    }

    public ImportOutcome FromWebcam()
    {
        var dlg = new WebcamQrWindow { Owner = Application.Current?.MainWindow };
        return dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.Result)
            ? new ImportOutcome(ImportStatus.Ok, dlg.Result)
            : new ImportOutcome(ImportStatus.Cancelled);
    }
}

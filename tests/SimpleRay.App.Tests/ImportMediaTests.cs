using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SimpleRay.App.Services;
using ZXing;
using ZXing.Common;

namespace SimpleRay.App.Tests;

public class ImportMediaTests
{
    [Fact]
    public void SimulatedScreenQr_ClosesCameraDialogWithDecodedLink()
    {
        WindowXaml.RunOnSta(() =>
        {
            var window = new WebcamQrWindow(WindowXaml.FindSource("tests/fixtures/camera/qr-screen.png"))
                { Opacity = 0, ShowActivated = false, ShowInTaskbar = false };
            var timeout = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
            timeout.Tick += (_, _) => { timeout.Stop(); window.Close(); };
            timeout.Start();
            try
            {
                Assert.True(window.ShowDialog());
                Assert.Equal("https://example.org/demo", window.Result);
            }
            finally { timeout.Stop(); }
        });
    }

    [Fact]
    public void FileAndClipboard_AutoDetectLinkAndQr()
    {
        WindowXaml.RunOnSta(() =>
        {
            const string link = "throne://subscribe?url=https%3A%2F%2Fexample.org%2Ffeed";
            var temp = Directory.CreateTempSubdirectory("sr-media-");
            try
            {
                var pixels = new BarcodeWriterPixelData { Format = BarcodeFormat.QR_CODE,
                    Options = new EncodingOptions { Width = 260, Height = 260 } }.Write(link);
                var image = BitmapSource.Create(pixels.Width, pixels.Height, 96, 96, PixelFormats.Bgra32, null, pixels.Pixels, pixels.Width * 4);
                string photo = PhotoRecognition.SaveSnapshot(image, temp.FullName);
                Assert.Equal(Path.Combine(temp.FullName, "screenshots"), Path.GetDirectoryName(photo));
                string disguised = Path.Combine(temp.FullName, "qr.conf");
                File.Move(photo, disguised);
                Assert.Equal(link, ImportCoordinator.ReadFile(disguised).Text);
                string config = Path.Combine(temp.FullName, "profile.png");
                File.WriteAllText(config, link);
                Assert.Equal(link, ImportCoordinator.ReadFile(config).Text);
                Assert.True(PhotoRecognition.IsImportable(link));
                Assert.False(PhotoRecognition.IsImportable("A photo of a screen"));

                var data = new DataObject();
                data.SetData(DataFormats.UnicodeText, "unrelated caption");
                data.SetData(DataFormats.Bitmap, image);
                Assert.Equal(link, ImportCoordinator.ReadClipboard(data).Text);
                data.SetData(DataFormats.UnicodeText, "https://example.net/sub");
                Assert.Equal("https://example.net/sub", ImportCoordinator.ReadClipboard(data).Text);
            }
            finally { temp.Delete(true); }
        });
    }
}

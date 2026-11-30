using System.IO;
using System.Windows.Media.Imaging;
using QRCoder;

namespace DeskTap.App.Ui;

/// <summary>二维码渲染（本地生成，不依赖网络）。</summary>
public static class QrRenderer
{
    public static BitmapSource Render(string text, int pixelsPerModule = 6)
    {
        using var generator = new QRCodeGenerator();
        var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var qr = new PngByteQRCode(data);
        var png = qr.GetGraphic(pixelsPerModule: pixelsPerModule);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        using var ms = new MemoryStream(png);
        image.StreamSource = ms;
        image.EndInit();
        image.Freeze();
        return image;
    }
}

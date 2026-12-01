using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace BotSpeaker;

internal sealed record SlideImage(string Name, BitmapSource Preview, string Jpeg)
{
    public static SlideImage Read(string path)
    {
        using var input = File.OpenRead(path);
        var frame = BitmapFrame.Create(input, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        int width = frame.PixelWidth, height = frame.PixelHeight;
        var orientation = 1;
        if (frame.Decoder is JpegBitmapDecoder && frame.Metadata is BitmapMetadata metadata &&
            metadata.GetQuery("/app1/ifd/{ushort=274}") is ushort value)
            orientation = value;

        input.Position = 0;
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.StreamSource = input;
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        if (Math.Max(width, height) > 1920) {
            if (width >= height) bitmap.DecodePixelWidth = 1920;
            else bitmap.DecodePixelHeight = 1920;
        }
        bitmap.EndInit();
        var transform = new TransformGroup();
        if (orientation is 2 or 4 or 5 or 7) transform.Children.Add(new ScaleTransform(-1, 1));
        var rotation = orientation switch { 3 or 4 => 180, 5 or 8 => 270, 6 or 7 => 90, _ => 0 };
        if (rotation != 0) transform.Children.Add(new RotateTransform(rotation));
        BitmapSource preview = transform.Children.Count == 0 ? bitmap : new TransformedBitmap(bitmap, transform);
        preview.Freeze();
        foreach (var quality in new[] { 90, 75, 50 }) {
            var encoder = new JpegBitmapEncoder { QualityLevel = quality };
            encoder.Frames.Add(BitmapFrame.Create(preview));
            using var output = new MemoryStream();
            encoder.Save(output);
            if (output.Length <= 1_376_256)
                return new(Path.GetFileName(path), preview, Convert.ToBase64String(output.ToArray()));
        }
        throw new AppException("Cannot fit the presentation image within Recall's size limit.");
    }
}

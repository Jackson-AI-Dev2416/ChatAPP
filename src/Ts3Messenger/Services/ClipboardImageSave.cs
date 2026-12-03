using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Bitmap = System.Drawing.Bitmap;

namespace Ts3Messenger.Services;

internal static class ClipboardImageSave
{
    public static bool TrySaveFromDataObject(IDataObject data, out string imagePath)
    {
        imagePath = "";
        var source = TryReadBitmapSource(data);
        if (source == null)
            return false;

        imagePath = SnapshotPaths.CreateTempCapturePath();
        try
        {
            SaveAsPng(source, imagePath);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static BitmapSource? TryReadBitmapSource(IDataObject data)
    {
        if (data.GetData(typeof(BitmapSource)) is BitmapSource direct)
            return EnsureReadable(direct);

        if (data.GetData(DataFormats.Bitmap) is BitmapSource fromBitmapFormat)
            return EnsureReadable(fromBitmapFormat);

        if (data.GetData(DataFormats.Bitmap) is Bitmap gdi)
        {
            try
            {
                var hbmp = gdi.GetHbitmap();
                try
                {
                    var src = Imaging.CreateBitmapSourceFromHBitmap(
                        hbmp,
                        IntPtr.Zero,
                        Int32Rect.Empty,
                        BitmapSizeOptions.FromEmptyOptions());
                    src.Freeze();
                    return src;
                }
                finally
                {
                    DeleteObject(hbmp);
                }
            }
            catch
            {
                return null;
            }
        }

        if (data.GetDataPresent("PNG"))
        {
            try
            {
                if (data.GetData("PNG") is MemoryStream ms)
                    return DecodePngStream(ms);
                if (data.GetData("PNG") is byte[] bytes)
                    return DecodePngStream(new MemoryStream(bytes));
            }
            catch
            {
                // fall through
            }
        }

        if (Clipboard.ContainsImage())
        {
            var clip = Clipboard.GetImage();
            return clip == null ? null : EnsureReadable(clip);
        }

        return null;
    }

    private static BitmapSource? DecodePngStream(Stream stream)
    {
        stream.Position = 0;
        var decoder = new PngBitmapDecoder(
            stream,
            BitmapCreateOptions.PreservePixelFormat,
            BitmapCacheOption.OnLoad);
        var frame = decoder.Frames.Count > 0 ? decoder.Frames[0] : null;
        return frame == null ? null : EnsureReadable(frame);
    }

    private static BitmapSource EnsureReadable(BitmapSource source)
    {
        if (source.CanFreeze)
        {
            if (!source.IsFrozen)
                source.Freeze();
            return source;
        }

        var converted = new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);
        converted.Freeze();
        return converted;
    }

    private static void SaveAsPng(BitmapSource source, string outputPath)
    {
        var encoded = source;
        if (encoded.Format != PixelFormats.Pbgra32)
        {
            encoded = new FormatConvertedBitmap(encoded, PixelFormats.Pbgra32, null, 0);
            encoded.Freeze();
        }

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(encoded));
        using var stream = File.Create(outputPath);
        encoder.Save(stream);
    }

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);
}
using ImageMagick;

namespace ShareBook.Helper.Image;

public static class ImageHelper
{
    private const long MaxPixels = 24_000_000;
    private const uint MaxDimension = 8192;
    private const int MaxBytes = 20 * 1024 * 1024;

    public static bool IsValidImage(byte[] imageBytes)
    {
        try
        {
            using var image = ReadImage(imageBytes);
            return true;
        }
        catch (MagickException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    // Choose a raster decoder explicitly. Do not invoke ImageMagick's format autodetection
    // (which also accepts documents, SVG and other formats we do not serve as covers).
    private static MagickFormat AllowedFormat(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(new byte[] { 0xff, 0xd8, 0xff }))
            return MagickFormat.Jpeg;
        if (bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            return MagickFormat.Png;
        if (bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..].StartsWith("WEBP"u8))
            return MagickFormat.WebP;
        if (bytes.StartsWith("GIF87a"u8) || bytes.StartsWith("GIF89a"u8))
            return MagickFormat.Gif;
        throw new ArgumentException("Formato de imagem não suportado.");
    }

    private static MagickImage ReadImage(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length == 0 || bytes.Length > MaxBytes)
            throw new ArgumentException("A imagem está vazia ou excede o tamanho permitido.");

        var settings = new MagickReadSettings { Format = AllowedFormat(bytes), FrameIndex = 0, FrameCount = 1 };
        using var header = new MagickImage();
        header.Ping(bytes, settings);
        CheckDimensions(header.Width, header.Height);
        return new MagickImage(bytes, settings);
    }

    private static void CheckDimensions(uint width, uint height)
    {
        if (width == 0 || height == 0 || width > MaxDimension || height > MaxDimension || (long)width * height > MaxPixels)
            throw new ArgumentException("A imagem excede as dimensões permitidas.");
    }

    public static string FormatImageName(string originalName, string slug)
    {
        var newFileName = originalName.Replace(Path.GetFileNameWithoutExtension(originalName), slug);

        return Path.GetFileName(newFileName);
    }

    public static string GenerateImageUrl(string imageName, string directory, string serverUrl)
    {
        return serverUrl + directory.Replace("wwwroot", "") + "/" + imageName;
    }

    public static string? FormatThumbnailName(string imageName)
    {
        if (string.IsNullOrWhiteSpace(imageName))
        {
            return null;
        }

        return $"{Path.GetFileNameWithoutExtension(Path.GetFileName(imageName))}.webp";
    }

    public static byte[] CreateBookThumbnail(
        byte[] imageBytes,
        int maxWidth = 360,
        int maxHeight = 540,
        int quality = 78,
        float sharpenSigma = 0.8f)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxHeight);
        using var image = ReadImage(imageBytes);
        image.AutoOrient();

        if (image.Width > maxWidth || image.Height > maxHeight)
        {
            image.FilterType = FilterType.Lanczos;
            image.Resize((uint)maxWidth, (uint)maxHeight);
            if (sharpenSigma > 0)
                image.Sharpen(0, sharpenSigma);
        }

        image.Strip();
        image.Quality = (uint)quality;
        return image.ToByteArray(MagickFormat.WebP);
    }

    public static byte[] ResizeImage(byte[] imageBytes, int scalefactor)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(scalefactor);
        using var image = ReadImage(imageBytes);
        var format = image.Format;
        image.AutoOrient();
        var width = checked((uint)Math.Max(1, (long)image.Width * scalefactor / 100));
        var height = checked((uint)Math.Max(1, (long)image.Height * scalefactor / 100));
        CheckDimensions(width, height);
        image.Resize(new MagickGeometry(width, height) { IgnoreAspectRatio = true });
        image.Strip();
        return image.ToByteArray(format);
    }
}

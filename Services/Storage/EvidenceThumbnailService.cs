using SkiaSharp;

namespace velios.Api.Services.Storage;

/// <summary>
/// Genera miniaturas JPEG de las evidencias para que el portal no tenga que
/// descargar la foto original (100-150 KB) solo para pintar una tarjeta de
/// 100x110 px. La miniatura se guarda junto al archivo original con el sufijo
/// <c>_thumb.jpg</c>; si ya existe y es más reciente que el original se reutiliza.
/// </summary>
public static class EvidenceThumbnailService
{
    public const int DefaultMaxSize = 320;
    public const int DefaultQuality = 75;

    /// <summary>
    /// Devuelve la ruta de la miniatura, generándola si hace falta.
    /// Retorna <c>null</c> si el archivo no existe o no se puede decodificar.
    /// </summary>
    public static string? EnsureThumbnail(string sourcePath, int maxSize = DefaultMaxSize, int quality = DefaultQuality)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
                return null;

            var directory = Path.GetDirectoryName(sourcePath);
            if (string.IsNullOrEmpty(directory))
                return null;

            var name = Path.GetFileNameWithoutExtension(sourcePath);
            var thumbPath = Path.Combine(directory, name + "_thumb.jpg");

            if (File.Exists(thumbPath) &&
                File.GetLastWriteTimeUtc(thumbPath) >= File.GetLastWriteTimeUtc(sourcePath))
            {
                return thumbPath;
            }

            using var codec = SKCodec.Create(sourcePath);
            if (codec is null)
                return null;

            var info = new SKImageInfo(
                codec.Info.Width,
                codec.Info.Height,
                SKColorType.Bgra8888,
                SKAlphaType.Premul);

            using var decoded = new SKBitmap(info);
            var result = codec.GetPixels(info, decoded.GetPixels());
            if (result != SKCodecResult.Success && result != SKCodecResult.IncompleteInput)
                return null;

            var origin = codec.EncodedOrigin;
            var sourceWidth = decoded.Width;
            var sourceHeight = decoded.Height;
            var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
                or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;

            var uprightWidth = swap ? sourceHeight : sourceWidth;
            var uprightHeight = swap ? sourceWidth : sourceHeight;

            // 1) Aplicar la orientación EXIF para que la foto no salga girada.
            using var upright = new SKBitmap(uprightWidth, uprightHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
            using (var canvas = new SKCanvas(upright))
            {
                canvas.SetMatrix(OriginMatrix(origin, sourceWidth, sourceHeight));
                canvas.DrawBitmap(decoded, 0, 0);
            }

            // 2) Reducir manteniendo proporción.
            var scale = Math.Min(1.0, (double)maxSize / Math.Max(uprightWidth, uprightHeight));
            var thumbWidth = Math.Max(1, (int)Math.Round(uprightWidth * scale));
            var thumbHeight = Math.Max(1, (int)Math.Round(uprightHeight * scale));

            using var resized = upright.Resize(
                new SKImageInfo(thumbWidth, thumbHeight, SKColorType.Bgra8888, SKAlphaType.Premul),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));

            // 3) Componer sobre blanco (por si el PNG tiene transparencia) y guardar.
            using var final = new SKBitmap(thumbWidth, thumbHeight, SKColorType.Bgra8888, SKAlphaType.Opaque);
            using (var canvas = new SKCanvas(final))
            {
                canvas.Clear(SKColors.White);
                if (resized is not null)
                {
                    canvas.DrawBitmap(resized, 0, 0);
                }
            }

            using var image = SKImage.FromBitmap(final);
            using var data = image.Encode(SKEncodedImageFormat.Jpeg, quality);
            if (data is null)
                return null;

            var tempPath = thumbPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write))
            {
                data.SaveTo(stream);
            }

            File.Move(tempPath, thumbPath, true);
            return thumbPath;
        }
        catch
        {
            // Una evidencia dañada no debe romper la página: el portal cae al original.
            return null;
        }
    }

    /// <summary>
    /// Matriz de Skia equivalente a la orientación EXIF (ver SKEncodedOrigin).
    /// </summary>
    private static SKMatrix OriginMatrix(SKEncodedOrigin origin, int width, int height) => origin switch
    {
        SKEncodedOrigin.TopRight => Matrix(-1, 0, width, 0, 1, 0),
        SKEncodedOrigin.BottomRight => Matrix(-1, 0, width, 0, -1, height),
        SKEncodedOrigin.BottomLeft => Matrix(1, 0, 0, 0, -1, height),
        SKEncodedOrigin.LeftTop => Matrix(0, 1, 0, 1, 0, 0),
        SKEncodedOrigin.RightTop => Matrix(0, -1, height, 1, 0, 0),
        SKEncodedOrigin.RightBottom => Matrix(0, -1, height, -1, 0, width),
        SKEncodedOrigin.LeftBottom => Matrix(0, 1, 0, -1, 0, width),
        _ => SKMatrix.Identity
    };

    private static SKMatrix Matrix(float scaleX, float skewX, float transX, float skewY, float scaleY, float transY) => new()
    {
        ScaleX = scaleX,
        SkewX = skewX,
        TransX = transX,
        SkewY = skewY,
        ScaleY = scaleY,
        TransY = transY,
        Persp0 = 0,
        Persp1 = 0,
        Persp2 = 1
    };
}

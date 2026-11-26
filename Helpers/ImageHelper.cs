using System.IO;
using System.Windows.Media.Imaging;
using AutoVeo.Models;

namespace AutoVeo.Helpers;

public static class ImageHelper
{
    public const long MaxBytes = 20L * 1024 * 1024;

    private static readonly Dictionary<string, string> MimeByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".webp"] = "image/webp",
    };

    public const string DialogFilter = "Images (*.png;*.jpg;*.jpeg;*.webp)|*.png;*.jpg;*.jpeg;*.webp";

    /// <summary>Throws <see cref="VeoApiException"/> if the file is missing, has an unsupported type or exceeds 20 MB.</summary>
    public static string ValidateAndGetMime(string path)
    {
        if (!File.Exists(path)) throw new VeoApiException($"The image file no longer exists:\n{path}");
        if (!MimeByExtension.TryGetValue(Path.GetExtension(path), out var mime))
            throw new VeoApiException("Unsupported image type. Use .png, .jpg or .webp.");
        if (new FileInfo(path).Length > MaxBytes)
            throw new VeoApiException("The image is larger than 20 MB.");
        return mime;
    }

    /// <summary>Reads and Base64-encodes the image for the API's <c>bytesBase64Encoded</c> field.</summary>
    public static async Task<(string Base64, string MimeType)> EncodeAsync(string path, CancellationToken ct)
    {
        var mime = ValidateAndGetMime(path);
        var bytes = await File.ReadAllBytesAsync(path, ct);
        return (Convert.ToBase64String(bytes), mime);
    }

    /// <summary>
    /// Loads a small, frozen thumbnail. Uses OnLoad caching so the file handle is released immediately
    /// (the user can then move/delete the source file). Returns null if WPF cannot decode it (e.g. WebP without the Windows codec).
    /// </summary>
    public static BitmapSource? TryLoadThumbnail(string path, int decodeWidth = 320)
    {
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            bmp.DecodePixelWidth = decodeWidth;
            bmp.UriSource = new Uri(path);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }
}

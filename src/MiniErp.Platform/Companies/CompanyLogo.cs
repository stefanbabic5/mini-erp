using Microsoft.AspNetCore.Http;
using PeachImage;

namespace MiniErp.Platform.Companies;

/// <summary>
/// Turns an uploaded file into the logo that is kept: a new PNG with only the picture. The file itself is never
/// kept, because it is read again for every printed invoice: a damaged one would be missing from the invoice without
/// an error or stop its printing, and a colour profile or a text hidden in a small file can take gigabytes of memory when it is read.
/// </summary>
internal static class CompanyLogo
{
    public const string ContentType = "image/png";

    /// <summary>For the uploaded file and for the kept one.</summary>
    public const int MaxBytes = 1024 * 1024;

    /// <summary>
    /// Width and height. A small file can hold a picture that needs gigabytes of memory when it is decoded. In print
    /// a logo is at most 60 mm wide, about 700 pixels at 300 dpi.
    /// </summary>
    public const int MaxPixels = 2000;

    private static readonly string TooLarge = $"The logo must be at most {MaxBytes / 1024 / 1024} MB.";

    // Metadata is everything in the file that is not the picture. Skipped, it is neither read nor saved again.
    private static readonly DecoderOptions OnlyThePicture = new()
    {
        AllowedFormats = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "png" },
        SkipMetadata = true,
    };

    /// <summary>The uploaded file, or null when it is larger than <see cref="MaxBytes"/>; the rest is then not read.</summary>
    public static async Task<byte[]?> ReadAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        // Without reading: above the web server's own limit (about 30 MB) the first read throws.
        if (request.ContentLength > MaxBytes)
        {
            return null;
        }

        var buffer = new byte[MaxBytes + 1];
        var length = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken);
        return length > MaxBytes ? null : buffer[..length];
    }

    /// <summary>The logo to keep, or the reason why the file cannot be one.</summary>
    public static (byte[]? Logo, string? Problem) Create(byte[]? file)
    {
        if (file is null)
        {
            return (null, TooLarge);
        }

        try
        {
            // The size is in the header, so a picture that is too large is refused before it is decoded.
            var info = Image.Identify(new MemoryStream(file), OnlyThePicture);
            if (info.Width > MaxPixels || info.Height > MaxPixels)
            {
                return (null, $"The logo must be at most {MaxPixels} x {MaxPixels} pixels.");
            }

            using var picture = Image.Load(file, OnlyThePicture);
            using var logo = new MemoryStream();
            picture.Save(logo, "png");
            return logo.Length > MaxBytes
                ? (null, $"{TooLarge} Saved again without extra data this one is larger; use a picture with fewer pixels.")
                : (logo.ToArray(), null);
        }
        catch (ImageFormatException)
        {
            return (null, "The logo must be a PNG picture.");
        }
    }
}

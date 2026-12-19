// ==============================================================================
// CTS ZERO TRUST ENGINE - CWE-20 AVATAR NORMALISER & MAGIC-BYTE VERIFIER
// Copyright (C) 2026 Cel-Tech-Serv Pty Ltd (https://celtechserv.com)
//
// License: GNU Affero General Public License v3.0 or later (AGPL-3.0-or-later)
// Attribution to Cel-Tech-Serv Pty Ltd must be preserved in all redistributions
// and derivative works in accordance with AGPLv3 Section 7.
// ==============================================================================

using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using CTS.ZeroTrust.Core;

namespace CTS.ZeroTrust.UI;

// ==============================================================================
// [LANDMARK START: SECTION_AVATAR_IMAGE_HELPER]
// Cross-platform Skia/Avalonia avatar decoder, resizer, and PNG/JPEG verifier
// ==============================================================================
public sealed class NormalisedAvatarPayload
{
    public bool Success { get; init; }
    public byte[] Bytes { get; init; } = Array.Empty<byte>();
    public string ContentType { get; init; } = "image/png";
    public Bitmap? PreviewBitmap { get; init; }
    public string? ErrorMessage { get; init; }
}

public static class AvatarImageHelper
{
    private const long MaxInputReadBytes = 25L * 1024L * 1024L; // 25 MiB raw read ceiling (CWE-20)
    private const int DirectPassthroughMaxBytes = 2 * 1024 * 1024; // 2 MiB direct passthrough
    private const int MaxDirectDimensionPx = 1024;
    private const int TargetScaledDimensionPx = 512;

    public static FilePickerFileType AvatarFilePickerFilter { get; } = new("Operator Avatar Images")
    {
        Patterns = new[] { "*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp" },
        MimeTypes = new[] { "image/png", "image/jpeg", "image/webp", "image/bmp" }
    };

    public static string BuildInitials(string? displayNameOrUsername)
    {
        if (string.IsNullOrWhiteSpace(displayNameOrUsername))
        {
            return "CTS";
        }

        string trimmed = displayNameOrUsername.Trim().TrimStart('@');
        string[] parts = trimmed.Split(new[] { ' ', '.', '_', '-' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
        {
            return string.Concat(char.ToUpperInvariant(parts[0][0]), char.ToUpperInvariant(parts[^1][0]));
        }

        return trimmed.Length >= 2
            ? trimmed[..2].ToUpperInvariant()
            : trimmed.ToUpperInvariant();
    }

    public static async Task<NormalisedAvatarPayload> LoadAndNormaliseAvatarAsync(IStorageFile pickedFile)
    {
        CtsDiagnostics.Trace("CTS-UI-AVATAR", $"Inspecting candidate avatar file '{pickedFile.Name}'...");

        try
        {
            await using Stream srcStream = await pickedFile.OpenReadAsync();
            using var rawMs = new MemoryStream();

            byte[] buffer = new byte[16 * 1024];
            long totalRead = 0;
            while (true)
            {
                int read = await srcStream.ReadAsync(buffer.AsMemory(0, buffer.Length));
                if (read <= 0)
                {
                    break;
                }

                totalRead += read;
                if (totalRead > MaxInputReadBytes)
                {
                    return new NormalisedAvatarPayload
                    {
                        Success = false,
                        ErrorMessage = "Selected image exceeds the 25 MiB local safety limit."
                    };
                }

                rawMs.Write(buffer, 0, read);
            }

            byte[] rawBytes = rawMs.ToArray();
            if (rawBytes.Length < 16)
            {
                return new NormalisedAvatarPayload
                {
                    Success = false,
                    ErrorMessage = "Selected image file is empty or truncated."
                };
            }

            // Decode with Avalonia/Skia first to verify structural image integrity
            rawMs.Position = 0;
            using var decoded = new Bitmap(rawMs);
            int srcW = decoded.PixelSize.Width;
            int srcH = decoded.PixelSize.Height;

            if (srcW < 16 || srcH < 16)
            {
                return new NormalisedAvatarPayload
                {
                    Success = false,
                    ErrorMessage = "Avatar image must be at least 16x16 pixels."
                };
            }

            bool isNativePng = HasPngSignature(rawBytes);
            bool isNativeJpeg = !isNativePng && HasJpegSignature(rawBytes);

            // Fast path: already a compact, verified PNG or JPEG within optimal dimensions
            if ((isNativePng || isNativeJpeg) &&
                rawBytes.Length <= DirectPassthroughMaxBytes &&
                srcW <= MaxDirectDimensionPx &&
                srcH <= MaxDirectDimensionPx)
            {
                string mime = isNativePng ? "image/png" : "image/jpeg";
                using var previewMs = new MemoryStream(rawBytes);
                var previewBmp = new Bitmap(previewMs);

                CtsDiagnostics.Trace("CTS-UI-AVATAR",
                    $"Avatar verified for direct upload ({srcW}x{srcH}, {rawBytes.Length} bytes, {mime}).");

                return new NormalisedAvatarPayload
                {
                    Success = true,
                    Bytes = rawBytes,
                    ContentType = mime,
                    PreviewBitmap = previewBmp
                };
            }

            // Normalisation path: proportionally downscale and encode to crisp PNG
            double scale = Math.Min(
                1.0,
                (double)TargetScaledDimensionPx / Math.Max(srcW, srcH));

            int targetW = Math.Max(16, (int)Math.Round(srcW * scale));
            int targetH = Math.Max(16, (int)Math.Round(srcH * scale));

            using var outMs = new MemoryStream();
            if (targetW != srcW || targetH != srcH)
            {
                using Bitmap scaled = decoded.CreateScaledBitmap(
                    new PixelSize(targetW, targetH),
                    BitmapInterpolationMode.HighQuality);
                scaled.Save(outMs);
            }
            else
            {
                decoded.Save(outMs);
            }

            byte[] pngBytes = outMs.ToArray();
            if (!HasPngSignature(pngBytes) || pngBytes.Length > 5 * 1024 * 1024)
            {
                return new NormalisedAvatarPayload
                {
                    Success = false,
                    ErrorMessage = "Normalised PNG exceeded the 5 MiB gateway ceiling."
                };
            }

            using var finalPreviewMs = new MemoryStream(pngBytes);
            var finalPreviewBmp = new Bitmap(finalPreviewMs);

            CtsDiagnostics.Trace("CTS-UI-AVATAR",
                $"Normalised '{pickedFile.Name}' ({srcW}x{srcH} -> {targetW}x{targetH} PNG, {pngBytes.Length} bytes).");

            return new NormalisedAvatarPayload
            {
                Success = true,
                Bytes = pngBytes,
                ContentType = "image/png",
                PreviewBitmap = finalPreviewBmp
            };
        }
        catch (Exception ex)
        {
            CtsDiagnostics.Warn("CTS-UI-AVATAR", $"Failed decoding candidate avatar '{pickedFile.Name}': {ex.Message}");
            return new NormalisedAvatarPayload
            {
                Success = false,
                ErrorMessage = "Unsupported or corrupted image file. Select a valid PNG or JPEG."
            };
        }
    }

    public static bool HasPngSignature(ReadOnlySpan<byte> data) =>
        data.Length >= 8 &&
        data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47 &&
        data[4] == 0x0D && data[5] == 0x0A && data[6] == 0x1A && data[7] == 0x0A;

    public static bool HasJpegSignature(ReadOnlySpan<byte> data) =>
        data.Length >= 4 &&
        data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF;
}
// ==============================================================================
// [LANDMARK END: SECTION_AVATAR_IMAGE_HELPER]
// ==============================================================================
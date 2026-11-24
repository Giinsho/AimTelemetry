using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using AimTelemetry.Shared.Contracts;
using AimTelemetry.Shared.Models;

namespace AimTelemetry.Shared.Security;

/// <summary>
/// Computes and verifies HMAC-SHA256 signatures for synced session payloads to prevent tampering.
/// </summary>
public static class PayloadSigner
{
    public static string ComputeSignature(
        Guid sessionId,
        string appName,
        double durationSec,
        SessionMetricsDto metrics,
        byte[] heatmapBlob,
        string secretKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(secretKey);

        var heatmapHash = Convert.ToHexString(SHA256.HashData(heatmapBlob));
        var canonical = string.Join('|',
            sessionId.ToString("D"),
            appName.Trim(),
            durationSec.ToString("F3", CultureInfo.InvariantCulture),
            metrics.TotalClicks.ToString(CultureInfo.InvariantCulture),
            metrics.AvgFlickSpeed.ToString("F3", CultureInfo.InvariantCulture),
            metrics.PeakFlickSpeed.ToString("F3", CultureInfo.InvariantCulture),
            metrics.ResolutionW.ToString(CultureInfo.InvariantCulture),
            metrics.ResolutionH.ToString(CultureInfo.InvariantCulture),
            heatmapHash);

        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secretKey));
        var mac = hmac.ComputeHash(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(mac);
    }

    public static bool VerifySignature(SyncSessionRequest request, string secretKey)
    {
        if (string.IsNullOrWhiteSpace(request.PayloadSignature))
        {
            return false;
        }

        var expected = ComputeSignature(
            request.SessionId,
            request.AppName,
            request.DurationSec,
            request.Metrics,
            request.HeatmapBlob,
            secretKey);

        var expectedBytes = Encoding.UTF8.GetBytes(expected);
        var actualBytes = Encoding.UTF8.GetBytes(request.PayloadSignature.Trim().ToUpperInvariant());

        return expectedBytes.Length == actualBytes.Length &&
               CryptographicOperations.FixedTimeEquals(expectedBytes, actualBytes);
    }
}

/// <summary>
/// Compresses and decompresses the 64x36 heatmap grid to/from a compact GZip BYTEA blob.
/// </summary>
public static class HeatmapCodec
{
    public static int ToGridX(double normX) =>
        Math.Clamp((int)(normX * TelemetryConstants.HeatmapCols), 0, TelemetryConstants.HeatmapCols - 1);

    public static int ToGridY(double normY) =>
        Math.Clamp((int)(normY * TelemetryConstants.HeatmapRows), 0, TelemetryConstants.HeatmapRows - 1);

    /// <summary>
    /// Encodes a [rows, cols] (36x64) grid of hit counts into a GZip-compressed binary payload.
    /// </summary>
    public static byte[] Compress(int[,] grid)
    {
        var rows = grid.GetLength(0);
        var cols = grid.GetLength(1);
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.SmallestSize, leaveOpen: true))
        using (var writer = new BinaryWriter(gzip))
        {
            writer.Write(rows);
            writer.Write(cols);
            for (var r = 0; r < rows; r++)
            {
                for (var c = 0; c < cols; c++)
                {
                    writer.Write(grid[r, c]);
                }
            }
        }
        return output.ToArray();
    }

    /// <summary>
    /// Decodes a GZip-compressed binary payload back into a [rows, cols] (36x64) double matrix for ScottPlot.
    /// </summary>
    public static double[,] DecompressToDoubleGrid(byte[] compressed)
    {
        if (compressed is null || compressed.Length == 0)
        {
            return new double[TelemetryConstants.HeatmapRows, TelemetryConstants.HeatmapCols];
        }

        using var input = new MemoryStream(compressed);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var reader = new BinaryReader(gzip);

        var rows = reader.ReadInt32();
        var cols = reader.ReadInt32();
        var grid = new double[rows, cols];

        for (var r = 0; r < rows; r++)
        {
            for (var c = 0; c < cols; c++)
            {
                grid[r, c] = reader.ReadInt32();
            }
        }

        return grid;
    }
}

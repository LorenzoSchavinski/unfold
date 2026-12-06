using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Unfold.Models;

namespace Unfold.Providers;

internal static class LocalAiArchiveHelper
{
    private const int DownloadBufferSize = 81_920;
    private const int ProgressThrottleMs = 100;
    private const int MaxRedirects = 5;
    private static readonly TimeSpan DownloadReadTimeout = TimeSpan.FromSeconds(60);

    internal static async Task DownloadFileAsync(
        HttpClient httpClient,
        string url,
        string destinationPath,
        string stage,
        long? fallbackTotalBytes,
        string? expectedSha256,
        Action<LocalAiDownloadProgress>? onProgress,
        CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await GetWithHttpsRedirectsAsync(httpClient, url, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        long? expectedLength = response.Content.Headers.ContentLength;
        long? totalBytes = expectedLength ?? fallbackTotalBytes;
        if (totalBytes is <= 0)
        {
            totalBytes = null;
        }

        if (onProgress is not null)
        {
            ReportProgress(onProgress, stage, 0, totalBytes);
        }

        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long bytesDownloaded = 0;

        await using (Stream responseStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
        await using (FileStream fileStream = new(
            destinationPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            DownloadBufferSize,
            useAsync: true))
        {
            byte[] buffer = new byte[DownloadBufferSize];
            long lastReportTick = Environment.TickCount64;

            while (true)
            {
                int bytesRead;
                using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    readCts.CancelAfter(DownloadReadTimeout);
                    try
                    {
                        bytesRead = await responseStream.ReadAsync(buffer.AsMemory(), readCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        throw new TimeoutException($"Download stalled for {(int)DownloadReadTimeout.TotalSeconds} seconds.");
                    }
                }

                if (bytesRead == 0)
                {
                    break;
                }

                hasher.AppendData(buffer, 0, bytesRead);
                await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken).ConfigureAwait(false);
                bytesDownloaded += bytesRead;

                if (onProgress is not null)
                {
                    long now = Environment.TickCount64;
                    if (now - lastReportTick >= ProgressThrottleMs)
                    {
                        lastReportTick = now;
                        ReportProgress(onProgress, stage, bytesDownloaded, totalBytes);
                    }
                }
            }

            if (expectedLength is > 0 && bytesDownloaded != expectedLength.Value)
                throw new IOException($"Download truncated: expected {expectedLength.Value} bytes, received {bytesDownloaded} bytes.");

            await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            string actualSha256 = Convert.ToHexString(hasher.GetHashAndReset());
            if (!string.Equals(actualSha256, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFile(destinationPath);
                throw new InvalidDataException("Downloaded file failed SHA256 verification.");
            }
        }

        if (onProgress is not null) ReportProgress(onProgress, stage, bytesDownloaded, totalBytes ?? bytesDownloaded);
    }

    private static async Task<HttpResponseMessage> GetWithHttpsRedirectsAsync(
        HttpClient httpClient,
        string url,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? currentUri) ||
            !string.Equals(currentUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Download URL must use HTTPS: '{url}'.");
        }

        for (int redirectCount = 0; ; redirectCount++)
        {
            HttpResponseMessage response = await httpClient
                .GetAsync(currentUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (!IsRedirectStatusCode(response.StatusCode))
            {
                return response;
            }

            Uri? location = response.Headers.Location;
            response.Dispose();

            if (redirectCount >= MaxRedirects)
            {
                throw new InvalidOperationException($"Download exceeded maximum of {MaxRedirects} redirects.");
            }

            if (location is null)
            {
                throw new InvalidOperationException("Download redirect response did not include a Location header.");
            }

            Uri nextUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
            if (!string.Equals(nextUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Refusing non-HTTPS download redirect to '{nextUri}'.");
            }

            currentUri = nextUri;
        }
    }

    private static bool IsRedirectStatusCode(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    internal static void ExtractZipSafely(string zipPath, string stagingDir, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(stagingDir);
        string stagingFull = Path.GetFullPath(stagingDir);
        string stagingRootWithSep = stagingFull.EndsWith(Path.DirectorySeparatorChar)
            || stagingFull.EndsWith(Path.AltDirectorySeparatorChar)
            ? stagingFull
            : stagingFull + Path.DirectorySeparatorChar;

        using ZipArchive archive = ZipFile.OpenRead(zipPath);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrEmpty(entry.Name)
                || entry.FullName.EndsWith('/')
                || entry.FullName.EndsWith('\\'))
            {
                continue;
            }

            string destinationPath = Path.GetFullPath(Path.Combine(stagingDir, entry.FullName));
            if (!destinationPath.StartsWith(stagingRootWithSep, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Archive entry '{entry.FullName}' escapes extraction directory.");
            }

            string? parentDir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }

            entry.ExtractToFile(destinationPath, overwrite: true);
        }
    }

    internal static string FlattenSingleRootDirectory(string stagingDir)
    {
        string current = stagingDir;
        while (Directory.GetFiles(current).Length == 0)
        {
            string[] subDirs = Directory.GetDirectories(current);
            if (subDirs.Length != 1)
            {
                break;
            }

            current = subDirs[0];
        }

        return current;
    }

    internal static void SwapDirectory(string sourceDir, string targetDir, string backupParentDir)
    {
        string? backupDir = null;
        if (Directory.Exists(targetDir))
        {
            backupDir = Path.Combine(backupParentDir, $"runtime-old-{Guid.NewGuid():N}");
            Directory.Move(targetDir, backupDir);
        }

        try
        {
            Directory.Move(sourceDir, targetDir);
        }
        catch
        {
            if (backupDir is not null && Directory.Exists(backupDir) && !Directory.Exists(targetDir))
            {
                try
                {
                    Directory.Move(backupDir, targetDir);
                }
                catch (IOException)
                {
                }
            }

            throw;
        }

        if (backupDir is not null)
        {
            TryDeleteDirectory(backupDir);
        }
    }

    internal static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void ReportProgress(
        Action<LocalAiDownloadProgress> onProgress,
        string stage,
        long bytesDownloaded,
        long? totalBytes)
    {
        if (totalBytes is > 0)
        {
            double fraction = Math.Clamp((double)bytesDownloaded / totalBytes.Value, 0.0, 1.0);
            onProgress(new LocalAiDownloadProgress(stage, bytesDownloaded, totalBytes, fraction, false));
            return;
        }

        onProgress(new LocalAiDownloadProgress(stage, bytesDownloaded, null, 0.0, true));
    }
}

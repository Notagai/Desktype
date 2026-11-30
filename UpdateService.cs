using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Diagnostics;

namespace Desktype;

internal sealed record AvailableUpdate(string Version, string Sha256, Uri ExecutableUrl);

internal static class UpdateService
{
    private const string RepositoryApi = "https://api.github.com/repos/Notagai/Desktype";
    private const string ReleaseBase = "https://github.com/Notagai/Desktype/releases/download/";
    private const int MetadataLimit = 1024 * 1024;
    private static readonly TimeSpan InactivityTimeout = TimeSpan.FromSeconds(30);
    private static readonly string? PublicKey = Assembly.GetExecutingAssembly()
        .GetCustomAttributes<AssemblyMetadataAttribute>()
        .SingleOrDefault(attribute => attribute.Key == "DesktypeUpdateKey")?.Value;

    public static bool CanUpdate => !string.IsNullOrWhiteSpace(PublicKey);
    private static readonly HttpClient Http = CreateHttpClient();

    public static string CurrentVersion
    {
        get
        {
            var version = Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(0, 0, 0);
            return $"{Math.Max(0, version.Major)}.{Math.Max(0, version.Minor)}.{Math.Max(0, version.Build)}";
        }
    }

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Desktype-Updater/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public static async Task<AvailableUpdate?> CheckAsync()
    {
        if (!CanUpdate)
            throw new InvalidOperationException("This build has no trusted update key. Install an official Desktype release to enable updates.");

        var metadata = await ReadMetadataAsync(new Uri($"{RepositoryApi}/releases/latest"), MetadataLimit);
        using var document = JsonDocument.Parse(metadata);
        var root = document.RootElement;
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean())
            return null;

        var tag = root.GetProperty("tag_name").GetString();
        if (tag is null || !Regex.IsMatch(tag, @"\Av[0-9]+\.[0-9]+\.[0-9]+\z")
            || !Version.TryParse(tag[1..], out var latestVersion))
            throw new InvalidDataException("The latest release has an invalid version tag.");
        if (latestVersion <= Version.Parse(CurrentVersion)) return null;

        var releaseUrl = ReleaseBase + tag;
        var manifest = await ReadMetadataAsync(new Uri($"{releaseUrl}/update-manifest.txt"), 1024);
        var signature = await ReadMetadataAsync(new Uri($"{releaseUrl}/update-manifest.sig"), 2048);
        return new AvailableUpdate(tag[1..], VerifyManifest(manifest, signature, tag, PublicKey!),
            new Uri($"{releaseUrl}/Desktype.exe"));
    }

    internal static string VerifyManifest(byte[] manifest, byte[] signature, string tag, string publicKey)
    {
        using var rsa = RSA.Create();
        var key = Convert.FromBase64String(publicKey);
        rsa.ImportSubjectPublicKeyInfo(key, out var bytesRead);
        if (bytesRead != key.Length || rsa.KeySize < 3072
            || !rsa.VerifyData(manifest, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pss))
            throw new InvalidDataException("The update manifest signature is invalid.");

        var match = Regex.Match(Encoding.ASCII.GetString(manifest),
            @"\ADesktype-update-v1\n" + Regex.Escape(tag) + @"\n([a-f0-9]{64})\n\z");
        if (!match.Success)
            throw new InvalidDataException("The signed manifest does not match the selected release.");
        return match.Groups[1].Value;
    }

    private static async Task<HttpResponseMessage> GetAsync(Uri uri, CancellationToken token)
    {
        for (var redirect = 0; redirect <= 5; redirect++)
        {
            if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0
                || uri.Host is not ("api.github.com" or "github.com" or "release-assets.githubusercontent.com"))
                throw new InvalidDataException("The update URL is outside the trusted GitHub hosts.");

            var response = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.IsSuccessStatusCode) return response;
            using (response)
            {
                if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308))
                    response.EnsureSuccessStatusCode();
                var location = response.Headers.Location
                    ?? throw new InvalidDataException("The update redirect has no destination.");
                uri = new Uri(uri, location);
            }
        }

        throw new InvalidDataException("The update exceeded the redirect limit.");
    }

    private static async Task<byte[]> ReadMetadataAsync(Uri uri, int limit)
    {
        using var timeout = new CancellationTokenSource(InactivityTimeout);
        using var response = await GetAsync(uri, timeout.Token);
        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
        using var output = new MemoryStream();
        var buffer = new byte[4096];
        int read;
        while ((read = await input.ReadAsync(buffer, timeout.Token)) != 0)
        {
            if (output.Length + read > limit)
                throw new InvalidDataException("Update metadata is too large.");
            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }

    public static async Task DownloadAndStartAsync(AvailableUpdate update, string executablePath,
        int processId, IProgress<UpdateProgressInfo>? progress = null)
    {
        var staged = $"{executablePath}.{Guid.NewGuid():N}.update";
        try
        {
            using var timeout = new CancellationTokenSource();
            using var original = File.OpenRead(executablePath);
            var originalHash = Convert.ToHexString(await SHA256.HashDataAsync(original));
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            progress?.Report(new UpdateProgressInfo("Connecting to GitHub…"));
            timeout.CancelAfter(InactivityTimeout);
            using (var response = await GetAsync(update.ExecutableUrl, timeout.Token))
            await using (var input = await response.Content.ReadAsStreamAsync(timeout.Token))
            await using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 81920, useAsync: true))
            {
                var contentLength = response.Content.Headers.ContentLength;
                var buffer = new byte[81920];
                var clock = Stopwatch.StartNew();
                long totalBytes = 0;
                progress?.Report(new UpdateProgressInfo("Downloading update…", 0, contentLength, contentLength is null));
                while (true)
                {
                    timeout.CancelAfter(InactivityTimeout);
                    var read = await input.ReadAsync(buffer, timeout.Token);
                    timeout.CancelAfter(Timeout.InfiniteTimeSpan);
                    if (read == 0) break;
                    hash.AppendData(buffer, 0, read);
                    await output.WriteAsync(buffer.AsMemory(0, read));
                    totalBytes += read;
                    if (clock.ElapsedMilliseconds < 100) continue;
                    progress?.Report(new UpdateProgressInfo("Downloading update…", totalBytes, contentLength, contentLength is null));
                    clock.Restart();
                }
            }

            progress?.Report(new UpdateProgressInfo("Verifying the signed update…"));
            if (!CryptographicOperations.FixedTimeEquals(hash.GetHashAndReset(), Convert.FromHexString(update.Sha256)))
                throw new InvalidDataException("The downloaded executable does not match the signed update manifest.");

            StartInstaller(staged, executablePath, processId, update.Sha256, originalHash);
        }
        catch (Exception error)
        {
            try { File.Delete(staged); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            if (error is OperationCanceledException)
                throw new TimeoutException("The update download stopped responding.", error);
            throw;
        }
    }

    private static void StartInstaller(string staged, string destination, int processId, string expectedHash, string originalHash)
    {
        const string script = """
$ErrorActionPreference = 'Stop'
$source = $env:DESKTYPE_UPDATE_SOURCE
$destination = $env:DESKTYPE_UPDATE_DESTINATION
$expected = $env:DESKTYPE_UPDATE_HASH
$original = $env:DESKTYPE_UPDATE_ORIGINAL_HASH
$backup = "$source.backup"
$log = "$source.log"
$replaceStarted = $false
$locked = $false
$mutex = $null
function Get-Sha256([string]$Path) {
    $stream = [IO.File]::OpenRead($Path)
    try {
        $sha256 = [System.Security.Cryptography.SHA256]::Create()
        try {
            [BitConverter]::ToString($sha256.ComputeHash($stream)).Replace('-', '')
        } finally {
            $sha256.Dispose()
        }
    } finally {
        $stream.Dispose()
    }
}
try {
    $parent = Get-Process -Id ([int]$env:DESKTYPE_UPDATE_PID) -ErrorAction SilentlyContinue
    if ($parent -and -not $parent.WaitForExit(120000)) {
        throw 'Timed out waiting for Desktype to close.'
    }

    $mutex = [System.Threading.Mutex]::new($false, $env:DESKTYPE_UPDATE_MUTEX)
    try { $locked = $mutex.WaitOne(0) }
    catch [System.Threading.AbandonedMutexException] { $locked = $true }
    if (-not $locked) { throw 'Another update is being installed.' }
    if ((Get-Sha256 $destination) -ne $original) {
        throw 'The installed application changed while the update was downloading.'
    }
    if ((Get-Sha256 $source) -ne $expected) {
        throw 'The staged update failed verification.'
    }

    $replaceStarted = $true
    [IO.File]::Replace($source, $destination, $backup)
    if ((Get-Sha256 $destination) -ne $expected) {
        throw 'The installed update failed verification.'
    }
    Start-Process -FilePath $destination
    Remove-Item -LiteralPath $backup -Force -ErrorAction SilentlyContinue
} catch {
    $details = $_.Exception.Message
    if ($replaceStarted -and [IO.File]::Exists($backup)) {
        try {
            if ((Get-Sha256 $backup) -ne $original) { throw 'Backup integrity check failed.' }
            if ([IO.File]::Exists($destination)) {
                [IO.File]::Replace($backup, $destination, [NullString]::Value)
            } else {
                [IO.File]::Move($backup, $destination)
            }
            $details += '\nThe previous executable was restored.'
        } catch {
            $details += "\nRollback failed: $($_.Exception.Message)\nBackup: $backup"
        }
    }
    $details = $details.Replace('\n', [Environment]::NewLine)
    try { [IO.File]::WriteAllText($log, $details) } catch {}
    [Console]::Error.WriteLine($details)
    if ($env:DESKTYPE_UPDATE_HEADLESS -ne '1') {
        try {
            Add-Type -AssemblyName PresentationFramework
            [System.Windows.MessageBox]::Show($details, 'Desktype update failed', 'OK', 'Warning') | Out-Null
        } catch {}
    }
    exit 1
} finally {
    if ($locked) { $mutex.ReleaseMutex() }
    if ($mutex) { $mutex.Dispose() }
    Remove-Item -LiteralPath $source -Force -ErrorAction SilentlyContinue
}
""";
        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                @"WindowsPowerShell\v1.0\powershell.exe"),
            UseShellExecute = false,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-EncodedCommand");
        start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script)));
        start.Environment.Remove("DESKTYPE_UPDATE_HEADLESS");
        start.Environment["DESKTYPE_UPDATE_SOURCE"] = staged;
        start.Environment["DESKTYPE_UPDATE_DESTINATION"] = destination;
        start.Environment["DESKTYPE_UPDATE_PID"] = processId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        start.Environment["DESKTYPE_UPDATE_HASH"] = expectedHash;
        start.Environment["DESKTYPE_UPDATE_ORIGINAL_HASH"] = originalHash;
        var pathHash = SHA256.HashData(Encoding.UTF8.GetBytes(destination.ToUpperInvariant()));
        start.Environment["DESKTYPE_UPDATE_MUTEX"] = $"Local\\DesktypeUpdate-{Convert.ToHexString(pathHash)}";
        using var process = Process.Start(start)
            ?? throw new InvalidOperationException("Couldn't start the update helper.");
    }
}

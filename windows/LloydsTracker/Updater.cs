using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;

namespace LloydsTracker;

public enum UpdateInstallKind { Idle, Downloading, Installing, Failed }

/// <summary>"Ažuriraj" state — the same texts in the pop-up, the menu and the settings
/// (mirrors the macOS UpdateInstallState).</summary>
public sealed record UpdateInstallState(UpdateInstallKind Kind, double Progress = 0, string Message = "")
{
    public static readonly UpdateInstallState Idle = new(UpdateInstallKind.Idle);

    public bool IsBusy => Kind is UpdateInstallKind.Downloading or UpdateInstallKind.Installing;
    public bool IsFailed => Kind == UpdateInstallKind.Failed;

    /// <summary>The button's label. After a failure the button leads to the manual download
    /// from the release page.</summary>
    public string ButtonLabel => Kind switch
    {
        UpdateInstallKind.Downloading => $"Preuzimam… {(int)Math.Round(Progress * 100)} %",
        UpdateInstallKind.Installing => "Ponovno pokrećem…",
        UpdateInstallKind.Failed => "Preuzmi ručno",
        _ => "Ažuriraj",
    };
}

/// <summary>One-click update (mirrors the macOS Updater): downloads the .exe from the GitHub
/// release next to the running one, checks it (size, SHA-256, version) and swaps it in.
///
/// A running .exe can't be overwritten, but Windows lets it be renamed: the running file
/// becomes <c>…exe.old</c>, the download takes its exact name and path (so no "(1)" copies
/// and the autostart entry stays valid), the new version starts with
/// <c>--after-update</c> (it waits for this one to exit — see Program) and deletes the
/// <c>.old</c>. No .bat or PowerShell. A file the app downloads itself carries no
/// Mark-of-the-Web, so SmartScreen doesn't ask either. Until the swap the running version
/// is never touched.</summary>
internal static class Updater
{
    /// <summary>Passed to the new version: Program waits for the old instance's mutex and the
    /// engine's resumed-session note says "ažurirana" instead of "računalo je bilo ugašeno".</summary>
    public const string AfterUpdateArg = "--after-update";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(2) };

    public static bool LaunchedAfterUpdate
        => Environment.GetCommandLineArgs().Contains(AfterUpdateArg, StringComparer.OrdinalIgnoreCase);

    public sealed class UpdateException(string message) : Exception(message);

    /// <summary>Downloads, checks and swaps in the new version, then starts it. On success the
    /// caller quits right away (the new instance is waiting for it).</summary>
    public static async Task InstallAsync(AvailableUpdate update, IProgress<double> progress)
    {
        if (update.Asset is not { } asset)
            throw new UpdateException($"Release nema datoteku {UpdateChecker.AssetName}.");
        string exe = Environment.ProcessPath ?? throw new UpdateException("Ne znam gdje je aplikacija.");
        if (!exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new UpdateException("Aplikacija nije pokrenuta iz .exe datoteke.");
        string newPath = exe + ".new";
        string oldPath = exe + ".old";

        try
        {
            await DownloadAsync(asset, newPath, progress).ConfigureAwait(true);
            VerifyVersion(newPath, update.Version);
        }
        catch (UnauthorizedAccessException)
        {
            TryDelete(newPath);
            throw new UpdateException($"Nemam pravo pisanja u {Path.GetDirectoryName(exe)}.");
        }
        catch
        {
            TryDelete(newPath);
            throw;
        }

        // The swap: the running file steps aside, the new one takes its name.
        try
        {
            TryDelete(oldPath);
            File.Move(exe, oldPath);
        }
        catch (Exception)
        {
            TryDelete(newPath);
            throw new UpdateException($"Ne mogu zamijeniti {Path.GetFileName(exe)}.");
        }
        try
        {
            File.Move(newPath, exe);
        }
        catch (Exception)
        {
            File.Move(oldPath, exe);
            TryDelete(newPath);
            throw new UpdateException($"Ne mogu zamijeniti {Path.GetFileName(exe)}.");
        }

        try
        {
            Process.Start(new ProcessStartInfo(exe, AfterUpdateArg)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
            });
        }
        catch (Exception)
        {
            // The new version won't start — put the running one back.
            File.Move(exe, newPath);
            File.Move(oldPath, exe);
            TryDelete(newPath);
            throw new UpdateException("Nova verzija se ne može pokrenuti.");
        }
    }

    /// <summary>Called at launch: the files left over from the previous version. Right after
    /// an update the old process may still hold its file for a moment, so this retries in the
    /// background for a few seconds; whatever stays locked goes at the next launch.</summary>
    public static void CleanUpOldVersion()
    {
        if (Environment.ProcessPath is not string exe) return;
        string[] leftovers = { exe + ".old", exe + ".new" };
        if (!leftovers.Any(File.Exists)) return;
        Task.Run(async () =>
        {
            for (int attempt = 0; attempt < 20 && leftovers.Any(File.Exists); attempt++)
            {
                foreach (var path in leftovers) TryDelete(path);
                await Task.Delay(250).ConfigureAwait(false);
            }
        });
    }

    // MARK: - Steps

    private static async Task DownloadAsync(UpdateAsset asset, string path, IProgress<double> progress)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, asset.Url);
        request.Headers.UserAgent.ParseAdd("LloydsTracker");
        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
            throw new UpdateException($"Preuzimanje nije uspjelo (HTTP {(int)response.StatusCode}).");

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0, reported = 0;
        await using (var source = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
        await using (var target = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var buffer = new byte[81920];
            int read;
            while ((read = await source.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
                hash.AppendData(buffer, 0, read);
                total += read;
                // Reported every 64 KB, not for every read.
                if (total - reported >= 64 * 1024)
                {
                    reported = total;
                    progress.Report(Math.Min(1, (double)total / Math.Max(asset.Size, 1)));
                }
            }
        }
        progress.Report(1);

        if (total != asset.Size)
            throw new UpdateException($"Preuzeta datoteka nije cijela ({total} od {asset.Size} B).");
        if (asset.Sha256 is string expected
            && Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant() != expected)
            throw new UpdateException("Preuzeta datoteka se ne poklapa s releaseom (SHA-256).");
    }

    /// <summary>The release CI stamps the version into the .exe (<c>-p:Version=X.Y.Z</c>). A
    /// file without a version resource is accepted on the SHA-256 alone.</summary>
    private static void VerifyVersion(string path, string version)
    {
        var info = FileVersionInfo.GetVersionInfo(path);
        if (info.FileMajorPart == 0 && info.FileMinorPart == 0 && info.FileBuildPart == 0) return;
        string actual = $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}";
        if (UpdateChecker.IsNewer(actual, version) || UpdateChecker.IsNewer(version, actual))
            throw new UpdateException($"Preuzeta datoteka nije verzija {version}.");
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception) { /* still locked — left for the next launch */ }
    }

    /// <summary>Short message for the user.</summary>
    public static string Message(Exception error) => error switch
    {
        UpdateException e => e.Message,
        HttpRequestException or TaskCanceledException => "Preuzimanje nije uspjelo (nema mreže?).",
        IOException => "Preuzimanje nije uspjelo.",
        _ => error.Message,
    };
}

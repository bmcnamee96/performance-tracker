using System.IO.Enumeration;
using System.Runtime.InteropServices;
using PerformanceTracker.Core.Models;

namespace PerformanceTracker.Infrastructure.Services;

/// <summary>Where the well-known folders are. <see cref="FromEnvironment"/> reads them for the signed-in user.</summary>
public sealed record StorageRoots(
    string UserProfile,
    string LocalAppData,
    string RoamingAppData,
    string Temp,
    string Windows,
    string AppData,
    IReadOnlyList<string> CloudRoots)
{
    public static StorageRoots FromEnvironment(string appDataFolder)
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] cloud = ["OneDrive", "OneDriveConsumer", "OneDriveCommercial"];
        return new StorageRoots(
            profile,
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            Path.GetTempPath(),
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            appDataFolder,
            cloud.Select(Environment.GetEnvironmentVariable).OfType<string>().Where(path => path.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }
}

/// <summary>Reads how full each drive is and measures the folders that usually take up the most space.</summary>
public sealed class StorageScanner(StorageRoots roots)
{
    /// <summary>The path that opens the Recycle Bin in Explorer.</summary>
    public const string RecycleBinShellPath = "shell:RecycleBinFolder";

    private const int BiggestFolderLimit = 12;

    /// <summary>Every fixed drive that is ready, e.g. C: and D:.</summary>
    public static IReadOnlyList<DriveSpaceSample> ReadDrives(DateTimeOffset now)
    {
        List<DriveSpaceSample> samples = [];
        foreach (DriveInfo drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType != DriveType.Fixed || !drive.IsReady || drive.TotalSize <= 0)
                {
                    continue;
                }

                samples.Add(new DriveSpaceSample(now, drive.Name.TrimEnd('\\'), drive.VolumeLabel, drive.TotalSize, drive.AvailableFreeSpace));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The drive went away or is locked (e.g. BitLocker); skip it.
            }
        }

        return samples;
    }

    /// <summary>The well-known space users, without the ones that don't exist on this PC.</summary>
    public IReadOnlyList<SpaceLocation> KnownLocations()
    {
        string local = roots.LocalAppData;
        string profile = roots.UserProfile;
        List<SpaceLocation> locations =
        [
            new("Recycle Bin", "Deleted files stay here until the bin is emptied.", SpaceGroup.Cleanable,
                [RecycleBinShellPath], SpaceLocationKind.RecycleBin),
            new("Temporary files", "Left behind by apps and installers. Windows Storage Sense can clear old ones.", SpaceGroup.Cleanable,
                [roots.Temp]),
            new("Windows temporary files", "Temporary files from Windows and services.", SpaceGroup.Cleanable,
                [Path.Combine(roots.Windows, "Temp")]),
            new("Windows Update downloads", "Installed updates' download files. Disk Cleanup or Storage Sense removes them.", SpaceGroup.Cleanable,
                [Path.Combine(roots.Windows, "SoftwareDistribution", "Download")]),
            new("Crash dumps and error reports", "Saved when apps crash. Only useful for troubleshooting.", SpaceGroup.Cleanable,
                [Path.Combine(local, "CrashDumps"), Path.Combine(local, "Microsoft", "Windows", "WER"), Path.Combine(roots.Windows, "Minidump")]),
            new("Browser caches", "Copies of web pages and images. Browsers download them again as needed.", SpaceGroup.Cleanable,
                BrowserCaches()),
            new("npm cache", "Packages Node.js downloaded. Clear with: npm cache clean --force", SpaceGroup.Cleanable,
                [Path.Combine(local, "npm-cache")]),
            new("pnpm and Yarn stores", "Packages pnpm or Yarn downloaded. Clear with: pnpm store prune / yarn cache clean", SpaceGroup.Cleanable,
                [Path.Combine(local, "pnpm", "store"), Path.Combine(local, "Yarn", "Cache")]),
            new("NuGet packages", ".NET packages. Restored again when a project builds. Clear with: dotnet nuget locals all --clear", SpaceGroup.Cleanable,
                [Path.Combine(profile, ".nuget", "packages"), Path.Combine(local, "NuGet", "v3-cache")]),
            new("Python package caches", "Downloads pip and uv keep. Clear with: pip cache purge / uv cache clean", SpaceGroup.Cleanable,
                [Path.Combine(local, "pip", "Cache"), Path.Combine(local, "uv", "cache")]),
            new("Gradle and Cargo caches", "Build tools' downloads. Fetched again when needed.", SpaceGroup.Cleanable,
                [Path.Combine(profile, ".gradle", "caches"), Path.Combine(profile, ".cargo", "registry")]),

            new("Downloads", "Files you downloaded. Installers and archives here are often no longer needed.", SpaceGroup.YourFiles,
                [Path.Combine(profile, "Downloads")]),
            new("Desktop", "Files saved on your desktop.", SpaceGroup.YourFiles,
                [Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)]),
            new("Documents", "Your documents. Files kept only in the cloud aren't counted.", SpaceGroup.YourFiles,
                [Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)]),
            new("Pictures", "Your photos and screenshots.", SpaceGroup.YourFiles,
                [Environment.GetFolderPath(Environment.SpecialFolder.MyPictures)]),
            new("Videos", "Your videos and screen recordings.", SpaceGroup.YourFiles,
                [Environment.GetFolderPath(Environment.SpecialFolder.MyVideos)]),
            new("Music", "Your music.", SpaceGroup.YourFiles,
                [Environment.GetFolderPath(Environment.SpecialFolder.MyMusic)]),
            new("WSL and Docker disks", "Linux disk images. They grow but don't shrink by themselves, even after you delete files inside Linux.",
                SpaceGroup.YourFiles, LinuxDiskImages()),
            new("Performance Tracker data", "This app's history and logs. Retention settings limit how much is kept.", SpaceGroup.YourFiles,
                [roots.AppData])
        ];

        return locations
            .Select(location => location with
            {
                Paths = location.Kind == SpaceLocationKind.RecycleBin ? location.Paths : location.Paths.Where(PathExists).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            })
            .Where(location => location.Paths.Count > 0)
            .ToArray();
    }

    /// <summary>
    /// The folders directly inside the user folder, with AppData split into its Local and Roaming folders' contents,
    /// leaving out any folder already listed in <paramref name="alreadyListed"/>. Listed paths inside a candidate,
    /// such as a WSL disk image, are excluded from it so they aren't counted twice.
    /// </summary>
    public IReadOnlyList<SpaceLocation> UserFolderCandidates(IEnumerable<SpaceLocation> alreadyListed)
    {
        string[] listedPaths = alreadyListed.SelectMany(location => location.Paths)
            .Where(path => !path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
            .Select(Normalize)
            .ToArray();
        HashSet<string> listed = new(listedPaths, StringComparer.OrdinalIgnoreCase);
        string appData = Path.Combine(roots.UserProfile, "AppData");
        IEnumerable<string> folders = ListFolders(roots.UserProfile)
            .Where(path => !string.Equals(Normalize(path), Normalize(appData), StringComparison.OrdinalIgnoreCase))
            .Concat(ListFolders(roots.LocalAppData))
            .Concat(ListFolders(roots.RoamingAppData))
            // OneDrive folders are reparse points, which ListFolders skips along with junctions.
            .Concat(roots.CloudRoots.Where(Directory.Exists));

        return folders
            .Where(path => !listed.Contains(Normalize(path)))
            .Select(path => new SpaceLocation(Path.GetRelativePath(roots.UserProfile, path), path, SpaceGroup.BiggestFolders, [path])
            {
                Excluded = listedPaths
                    .Where(inner => inner.StartsWith(Normalize(path) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    .ToArray()
            })
            .ToArray();
    }

    /// <summary>Keeps the largest of the user-folder candidates: at most twelve, each at least 100 MB.</summary>
    public static IReadOnlyList<SpaceUsage> Biggest(IEnumerable<SpaceUsage> candidates) =>
        candidates.Where(usage => usage.Bytes >= 100L * 1024 * 1024)
            .OrderByDescending(usage => usage.Bytes)
            .Take(BiggestFolderLimit)
            .ToArray();

    /// <summary>
    /// Adds up the size of everything in the location. Files kept only in the cloud are not counted. Large folders
    /// report the running total to <paramref name="progress"/> every few thousand files.
    /// </summary>
    public SpaceUsage Measure(SpaceLocation location, CancellationToken cancellationToken, IProgress<long>? progress = null)
    {
        const int ProgressEvery = 5_000;
        if (location.Kind == SpaceLocationKind.RecycleBin)
        {
            return MeasureRecycleBin(location);
        }

        long bytes = 0;
        long files = 0;
        bool incomplete = false;
        foreach (string path in location.Paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (File.Exists(path))
            {
                bytes += new FileInfo(path).Length;
                files++;
                continue;
            }

            try
            {
                using SizeEnumerator enumerator = new(path, IsCloud(path), location.Excluded, cancellationToken);
                while (enumerator.MoveNext())
                {
                    bytes += enumerator.Current;
                    files++;
                    if (files % ProgressEvery == 0)
                    {
                        progress?.Report(bytes);
                    }
                }

                incomplete |= enumerator.HadErrors;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                incomplete = true;
            }
        }

        return new SpaceUsage(location, bytes, files, incomplete);
    }

    /// <summary>Empties the Recycle Bin on every drive. Windows shows its own progress window.</summary>
    public static void EmptyRecycleBin(nint owner)
    {
        const uint NoConfirmation = 0x1;
        int result = SHEmptyRecycleBin(owner, null, NoConfirmation);
        // E_UNEXPECTED means the bin was already empty.
        if (result < 0 && result != unchecked((int)0x8000FFFF))
        {
            Marshal.ThrowExceptionForHR(result);
        }
    }

    private static SpaceUsage MeasureRecycleBin(SpaceLocation location)
    {
        RecycleBinInfo info = new() { Size = Marshal.SizeOf<RecycleBinInfo>() };
        return SHQueryRecycleBin(null, ref info) < 0
            ? new SpaceUsage(location, 0, 0, Incomplete: true)
            : new SpaceUsage(location, info.Bytes, info.Items, Incomplete: false);
    }

    private string[] BrowserCaches()
    {
        string local = roots.LocalAppData;
        string[] chromium =
        [
            Path.Combine(local, "Google", "Chrome", "User Data"),
            Path.Combine(local, "Microsoft", "Edge", "User Data"),
            Path.Combine(local, "BraveSoftware", "Brave-Browser", "User Data")
        ];
        string[] cacheFolders = ["Cache", "Code Cache", "GPUCache", "Service Worker\\CacheStorage"];
        IEnumerable<string> chromiumCaches = chromium
            .SelectMany(ListFolders)
            .SelectMany(profile => cacheFolders.Select(folder => Path.Combine(profile, folder)));
        IEnumerable<string> firefoxCaches = ListFolders(Path.Combine(local, "Mozilla", "Firefox", "Profiles"))
            .Select(profile => Path.Combine(profile, "cache2"));
        return [.. chromiumCaches, .. firefoxCaches];
    }

    private string[] LinuxDiskImages()
    {
        string local = roots.LocalAppData;
        IEnumerable<string> storeDistros = ListFolders(Path.Combine(local, "Packages"))
            .Select(package => Path.Combine(package, "LocalState", "ext4.vhdx"));
        IEnumerable<string> wslDistros = ListFolders(Path.Combine(local, "wsl"))
            .Select(folder => Path.Combine(folder, "ext4.vhdx"));
        return [.. storeDistros, .. wslDistros, Path.Combine(local, "Docker", "wsl")];
    }

    private static IEnumerable<string> ListFolders(string path)
    {
        try
        {
            return Directory.Exists(path)
                ? new DirectoryInfo(path)
                    .EnumerateDirectories("*", new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint })
                    .Select(directory => directory.FullName)
                    .ToArray()
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static bool PathExists(string path) => Directory.Exists(path) || File.Exists(path);

    private bool IsCloud(string path) =>
        roots.CloudRoots.Any(root => Normalize(path).StartsWith(Normalize(root), StringComparison.OrdinalIgnoreCase));

    private static string Normalize(string path) =>
        path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase) ? path : Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    /// <summary>
    /// Walks a folder tree yielding file sizes. Doesn't follow links and junctions (they'd count files twice), except
    /// inside OneDrive where every folder is one. Skips files that live only in the cloud, and excluded paths.
    /// </summary>
    private sealed class SizeEnumerator(string directory, bool insideCloudFolder, IReadOnlyList<string> excluded, CancellationToken cancellationToken)
        : FileSystemEnumerator<long>(directory, new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
            ReturnSpecialDirectories = false
        })
    {
        private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;
        private const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;

        private readonly HashSet<string> _excluded = new(excluded, StringComparer.OrdinalIgnoreCase);

        public bool HadErrors { get; private set; }

        protected override bool ShouldIncludeEntry(ref FileSystemEntry entry)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return !entry.IsDirectory && (entry.Attributes & (FileAttributes.Offline | RecallOnDataAccess | RecallOnOpen)) == 0 &&
                !IsExcluded(ref entry);
        }

        protected override bool ShouldRecurseIntoEntry(ref FileSystemEntry entry) =>
            (insideCloudFolder || (entry.Attributes & FileAttributes.ReparsePoint) == 0) && !IsExcluded(ref entry);

        // Building the full path allocates, so only do it when something is excluded.
        private bool IsExcluded(ref FileSystemEntry entry) => _excluded.Count > 0 && _excluded.Contains(entry.ToFullPath());

        protected override long TransformEntry(ref FileSystemEntry entry) => entry.Length;

        protected override bool ContinueOnError(int error)
        {
            HadErrors = true;
            return true;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RecycleBinInfo
    {
        public int Size;
        public long Bytes;
        public long Items;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string? rootPath, ref RecycleBinInfo info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(nint owner, string? rootPath, uint flags);
}

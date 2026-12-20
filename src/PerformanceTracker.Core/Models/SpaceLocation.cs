namespace PerformanceTracker.Core.Models;

/// <summary>How a location's space is usually dealt with.</summary>
public enum SpaceGroup
{
    /// <summary>Caches, temporary files and the Recycle Bin: usually safe to clear.</summary>
    Cleanable,

    /// <summary>Folders that hold your own files or tools' data: review before deleting anything.</summary>
    YourFiles,

    /// <summary>The largest folders directly inside the user folder, whatever they are.</summary>
    BiggestFolders
}

public enum SpaceLocationKind
{
    /// <summary>Files and folders on disk, measured by adding up file sizes.</summary>
    Folders,

    /// <summary>The Recycle Bin, measured through Windows.</summary>
    RecycleBin
}

/// <summary>
/// A place that often takes up a lot of disk space, e.g. the temporary files folder. <c>Paths</c> are folders or
/// files measured together; the first one is what "Open" shows.
/// </summary>
public sealed record SpaceLocation(
    string Name,
    string Description,
    SpaceGroup Group,
    IReadOnlyList<string> Paths,
    SpaceLocationKind Kind = SpaceLocationKind.Folders)
{
    /// <summary>Folders or files inside <see cref="Paths"/> that aren't counted, because another location counts them.</summary>
    public IReadOnlyList<string> Excluded { get; init; } = [];
}

/// <summary>How much space one location takes up. <c>Incomplete</c> means some files couldn't be read, so it may be more.</summary>
public sealed record SpaceUsage(SpaceLocation Location, long Bytes, long FileCount, bool Incomplete);

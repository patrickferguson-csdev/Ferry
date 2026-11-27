namespace Ferry.Core.Transfers;

/// <summary>Builds a <see cref="TransferManifest"/> from the files and folders a user picked.</summary>
internal static class ManifestBuilder
{
    public const int MinPieceSize = 1 << 20;
    public const int MaxPieceSize = 4 << 20;

    static readonly EnumerationOptions EnumerateEverything = new()
    {
        AttributesToSkip = 0,
        IgnoreInaccessible = false,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
    };

    public static (TransferManifest Manifest, string[] Sources) Build(IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
    {
        if (paths.Count == 0) throw new ArgumentException("Nothing was selected to send.", nameof(paths));

        var files = new List<ManifestFile>();
        var sources = new List<string>();
        var directories = new List<string>();
        var roots = new List<string>();
        var usedRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;

        foreach (var raw in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));

            if (Directory.Exists(full))
            {
                var name = Path.GetFileName(full);
                if (string.IsNullOrEmpty(name))
                    throw new InvalidOperationException($"Ferry can't send a whole drive ({full}). Pick a folder instead.");

                var root = ReserveRoot(name, usedRoots);
                EnsureValid(root, full);
                roots.Add(root);
                directories.Add(root);
                Walk(new DirectoryInfo(full), root);
            }
            else if (File.Exists(full))
            {
                var info = new FileInfo(full);
                var root = ReserveRoot(info.Name, usedRoots);
                roots.Add(root);
                AddFile(info, root);
            }
            else
            {
                throw new FileNotFoundException($"'{full}' doesn't exist anymore.", full);
            }
        }

        var manifest = new TransferManifest
        {
            Id = Guid.NewGuid(),
            Name = TransferManifest.DescribeRoots(roots),
            TotalSize = total,
            PieceSize = ChoosePieceSize(total),
            Roots = roots,
            Directories = directories,
            Files = files,
        };

        return (manifest, sources.ToArray());

        void Walk(DirectoryInfo directory, string relative)
        {
            foreach (var entry in directory.EnumerateFileSystemInfos("*", EnumerateEverything))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var childRelative = relative + "/" + entry.Name;

                if (entry is DirectoryInfo subdirectory)
                {
                    // Skip junctions and directory symlinks: they can loop or point outside the selection.
                    if ((subdirectory.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    EnsureValid(childRelative, subdirectory.FullName);
                    directories.Add(childRelative);
                    Walk(subdirectory, childRelative);
                }
                else if (entry is FileInfo file)
                {
                    AddFile(file, childRelative);
                }
            }
        }

        void AddFile(FileInfo info, string relative)
        {
            EnsureValid(relative, info.FullName);
            long size = info.Length;

            // A symlinked file reports the link's size; we send the target's contents.
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 && info.ResolveLinkTarget(returnFinalTarget: true) is FileInfo { Exists: true } target)
                size = target.Length;

            files.Add(new ManifestFile { Path = relative, Size = size, Modified = info.LastWriteTimeUtc.Ticks });
            sources.Add(info.FullName);
            total = checked(total + size);
        }
    }

    public static int ChoosePieceSize(long totalSize)
    {
        // Roughly 2048 pieces per transfer, clamped to 1–4 MiB: small pieces spread small
        // transfers across connections, large pieces keep per-piece overhead negligible.
        int size = MinPieceSize;
        while (size < MaxPieceSize && totalSize / size > 2048) size <<= 1;
        return size;
    }

    static void EnsureValid(string relative, string fullPath)
    {
        if (!PathSafety.IsValidRelativePath(relative))
            throw new InvalidOperationException($"'{fullPath}' has a name that can't be sent. Rename it and try again.");
    }

    static string ReserveRoot(string name, HashSet<string> used)
    {
        if (used.Add(name)) return name;
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        for (int i = 2; ; i++)
        {
            var candidate = $"{stem} ({i}){extension}";
            if (used.Add(candidate)) return candidate;
        }
    }
}

/// <summary>Checks a manifest received from another device before anything touches the disk.</summary>
internal static class ManifestValidator
{
    const int MaxEntries = 2_000_000;

    /// <summary>32 TiB at the largest piece size; keeps the receiver's piece table small (32 MB at most).</summary>
    const long MaxPieces = 8L * 1024 * 1024;

    static string Shown(string? path) => TextSafety.Clean(path, 80);

    public static string? Validate(TransferManifest manifest)
    {
        if (manifest.Id == Guid.Empty) return "The transfer has no id.";
        if (manifest.PieceSize is < ManifestBuilder.MinPieceSize or > ManifestBuilder.MaxPieceSize) return "The transfer uses an unsupported piece size.";
        if (manifest.Roots.Count == 0) return "The transfer is empty.";
        if (manifest.Files.Count > MaxEntries || manifest.Directories.Count > MaxEntries) return "The transfer contains too many files.";

        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in manifest.Roots)
        {
            if (!PathSafety.IsValidName(root) || !roots.Add(root)) return $"The transfer contains an invalid name ('{Shown(root)}').";
        }

        var filePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var allPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;

        foreach (var file in manifest.Files)
        {
            if (!PathSafety.IsValidRelativePath(file.Path) || !roots.Contains(PathSafety.FirstSegment(file.Path)) || file.Size < 0 || !allPaths.Add(file.Path))
                return $"The transfer contains an invalid file ('{Shown(file.Path)}').";
            filePaths.Add(file.Path);
            try
            {
                total = checked(total + file.Size);
            }
            catch (OverflowException)
            {
                return "The transfer size is invalid.";
            }
        }

        foreach (var directory in manifest.Directories)
        {
            if (!PathSafety.IsValidRelativePath(directory) || !roots.Contains(PathSafety.FirstSegment(directory)) || !allPaths.Add(directory))
                return $"The transfer contains an invalid folder ('{Shown(directory)}').";
        }

        if (total != manifest.TotalSize) return "The transfer size doesn't add up.";
        if (manifest.PieceCount > MaxPieces) return "The transfer is too large.";

        // No entry may live "inside" a file (e.g. a file "a" and a file "a/b").
        foreach (var path in allPaths)
        {
            for (int slash = path.IndexOf('/'); slash > 0; slash = path.IndexOf('/', slash + 1))
            {
                if (filePaths.Contains(path[..slash])) return $"The transfer contains conflicting paths ('{Shown(path)}').";
            }
        }

        return null;
    }
}

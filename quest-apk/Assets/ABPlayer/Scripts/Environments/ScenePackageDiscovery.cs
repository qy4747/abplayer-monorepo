using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ABPlayer
{
    public enum PackageHeaderKind
    {
        Unknown = 0,
        UnityFS = 1,
        CreatorPacked = 2
    }

    public readonly struct DiscoveredPackageFile
    {
        public readonly string RelativePath;
        public readonly string NormalizedPath;
        public readonly string FullPath;
        public readonly string Stem;
        public readonly long Length;
        public readonly long LastWriteUtcTicks;
        public readonly int Depth;
        public readonly bool InCreators;

        public DiscoveredPackageFile(
            string relativePath,
            string fullPath,
            long length,
            long lastWriteUtcTicks,
            int depth,
            bool inCreators)
        {
            RelativePath = relativePath;
            NormalizedPath = NormalizeRelativePath(relativePath);
            FullPath = fullPath;
            Stem = Path.GetFileNameWithoutExtension(fullPath) ?? "";
            Length = length;
            LastWriteUtcTicks = lastWriteUtcTicks;
            Depth = depth;
            InCreators = inCreators;
        }

        public static string NormalizeRelativePath(string path) =>
            string.IsNullOrEmpty(path) ? "" : path.Replace('\\', '/');
    }

    public readonly struct OfficialSceneDescriptor
    {
        public readonly string Id;
        public readonly string Title;
        public readonly long ExpectedBytes;
        public readonly string ExpectedSha256;

        public OfficialSceneDescriptor(string id, string title, long expectedBytes = 0, string expectedSha256 = null)
        {
            Id = id ?? "";
            Title = title ?? "";
            ExpectedBytes = expectedBytes;
            ExpectedSha256 = expectedSha256 ?? "";
        }
    }

    // Shared pure-C# discovery and matching rules for .abscene files under ABPlayerScenes/.
    // Accepts Chinese, English, or mixed filenames placed in any subfolder (up to MaxScanDepth).
    public static class ScenePackageDiscovery
    {
        public const string CreatorFolder = "Creators";
        public const int MaxScanDepth = 6;
        public const int MaxScannedFiles = 512;
        public const int MaxCreatorScenes = 128;
        public const long MaxOfficialBytes = 512L * 1024 * 1024;

        const string CreatorMagic = "ABPSC001";
        const string UnityMagic = "UnityFS\0";

        static readonly Regex DynamicIdRegex = new(@"\A[a-z0-9][a-z0-9-]{0,62}\z", RegexOptions.Compiled);
        static readonly Regex Sha256Regex = new(@"\A[0-9a-f]{64}\z", RegexOptions.Compiled);
        static readonly Regex CopySuffixRegex = new(@"(?:\s*(?:\(\d+\)|（\d+）|\[\d+\]))+$", RegexOptions.Compiled);

        public static bool IsValidDynamicId(string value) =>
            !string.IsNullOrEmpty(value) && value != "passthrough" && DynamicIdRegex.IsMatch(value);

        public static bool IsValidSha256(string value) =>
            !string.IsNullOrEmpty(value) && Sha256Regex.IsMatch(value);

        public static bool IsValidExportFileTitle(string title)
        {
            if (string.IsNullOrWhiteSpace(title) || title.Length > 32 || title != title.Trim())
                return false;
            if (title.StartsWith(".", StringComparison.Ordinal) || title.EndsWith(".", StringComparison.Ordinal))
                return false;
            if (title.EndsWith(".abscene", StringComparison.OrdinalIgnoreCase))
                return false;
            if (title.IndexOfAny("<>:\"/\\|?*".ToCharArray()) >= 0)
                return false;
            for (int i = 0; i < title.Length; i++)
                if (char.IsControl(title[i])) return false;
            return true;
        }

        public static string StripCopySuffix(string stem)
        {
            if (string.IsNullOrWhiteSpace(stem)) return "";
            return CopySuffixRegex.Replace(stem.Trim(), "").Trim();
        }

        public static bool ShouldSkipDirectoryName(string name) =>
            string.IsNullOrEmpty(name) ||
            name.StartsWith(".", StringComparison.Ordinal) ||
            string.Equals(name, "__MACOSX", StringComparison.OrdinalIgnoreCase);

        public static bool ShouldSkipFileName(string name) =>
            string.IsNullOrEmpty(name) ||
            name.StartsWith(".", StringComparison.Ordinal) ||
            !name.EndsWith(".abscene", StringComparison.OrdinalIgnoreCase);

        public static PackageHeaderKind PeekHeader(string path)
        {
            try
            {
                using var input = File.OpenRead(path);
                byte[] header = new byte[8];
                int read = 0;
                while (read < header.Length)
                {
                    int n = input.Read(header, read, header.Length - read);
                    if (n <= 0) return PackageHeaderKind.Unknown;
                    read += n;
                }
                string magic = Encoding.ASCII.GetString(header, 0, 8);
                if (magic == CreatorMagic) return PackageHeaderKind.CreatorPacked;
                if (magic == UnityMagic) return PackageHeaderKind.UnityFS;
                return PackageHeaderKind.Unknown;
            }
            catch
            {
                return PackageHeaderKind.Unknown;
            }
        }

        public static string ComputeSha256(string path, long offset = 0)
        {
            using var stream = File.OpenRead(path);
            if (offset > 0) stream.Position = offset;
            using var hash = SHA256.Create();
            return BitConverter.ToString(hash.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        public static List<DiscoveredPackageFile> EnumeratePackages(string root)
        {
            var results = new List<DiscoveredPackageFile>();
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return results;

            var queue = new Queue<(string fullDir, string relDir, int depth, bool inCreators)>();
            queue.Enqueue((root, "", 0, false));

            while (queue.Count > 0 && results.Count < MaxScannedFiles)
            {
                var (fullDir, relDir, depth, inCreators) = queue.Dequeue();

                string[] files;
                try { files = Directory.GetFiles(fullDir); }
                catch { files = Array.Empty<string>(); }
                Array.Sort(files, StringComparer.Ordinal);

                for (int i = 0; i < files.Length && results.Count < MaxScannedFiles; i++)
                {
                    string filePath = files[i];
                    string name = Path.GetFileName(filePath);
                    if (ShouldSkipFileName(name)) continue;
                    try
                    {
                        var info = new FileInfo(filePath);
                        if (!info.Exists || info.Length <= 0) continue;
                        if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        string rel = string.IsNullOrEmpty(relDir) ? name : Path.Combine(relDir, name);
                        results.Add(new DiscoveredPackageFile(
                            rel,
                            info.FullName,
                            info.Length,
                            info.LastWriteTimeUtc.Ticks,
                            depth,
                            inCreators));
                    }
                    catch { }
                }

                if (depth >= MaxScanDepth) continue;

                string[] subdirs;
                try { subdirs = Directory.GetDirectories(fullDir); }
                catch { subdirs = Array.Empty<string>(); }
                Array.Sort(subdirs, StringComparer.Ordinal);

                for (int i = 0; i < subdirs.Length; i++)
                {
                    string subFull = subdirs[i];
                    string subName = Path.GetFileName(subFull);
                    if (ShouldSkipDirectoryName(subName)) continue;
                    try
                    {
                        var dirInfo = new DirectoryInfo(subFull);
                        if (!dirInfo.Exists || (dirInfo.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        bool childInCreators = inCreators ||
                            (depth == 0 && string.Equals(subName, CreatorFolder, StringComparison.OrdinalIgnoreCase));
                        string subRel = string.IsNullOrEmpty(relDir) ? subName : Path.Combine(relDir, subName);
                        queue.Enqueue((subFull, subRel, depth + 1, childInCreators));
                    }
                    catch { }
                }
            }

            return results;
        }

        // Priority for creator scenes:
        // 0: Creators/ direct children
        // 1: Creators/** subdirectories (shallowest first)
        // 2: Root direct children
        // 3: Other subdirectories under Root (shallowest first)
        public static List<DiscoveredPackageFile> OrderForCreatorDiscovery(IReadOnlyList<DiscoveredPackageFile> scanned)
        {
            var ordered = new List<DiscoveredPackageFile>(scanned.Count);
            for (int i = 0; i < scanned.Count; i++) ordered.Add(scanned[i]);
            ordered.Sort((a, b) =>
            {
                int ba = CreatorBucket(a);
                int bb = CreatorBucket(b);
                if (ba != bb) return ba.CompareTo(bb);
                if (a.Depth != b.Depth) return a.Depth.CompareTo(b.Depth);
                return StringComparer.Ordinal.Compare(a.NormalizedPath, b.NormalizedPath);
            });
            return ordered;
        }

        // Priority for official scenes:
        // 0: Root direct children
        // 1: Other non-Creators subdirectories under Root (shallowest first)
        // 2: Creators/ direct children
        // 3: Creators/** subdirectories (shallowest first)
        public static List<DiscoveredPackageFile> OrderForOfficialDiscovery(IReadOnlyList<DiscoveredPackageFile> scanned)
        {
            var ordered = new List<DiscoveredPackageFile>(scanned.Count);
            for (int i = 0; i < scanned.Count; i++) ordered.Add(scanned[i]);
            ordered.Sort((a, b) =>
            {
                int ba = OfficialBucket(a);
                int bb = OfficialBucket(b);
                if (ba != bb) return ba.CompareTo(bb);
                if (a.Depth != b.Depth) return a.Depth.CompareTo(b.Depth);
                return StringComparer.Ordinal.Compare(a.NormalizedPath, b.NormalizedPath);
            });
            return ordered;
        }

        static int CreatorBucket(in DiscoveredPackageFile f)
        {
            if (f.InCreators) return f.Depth <= 1 ? 0 : 1;
            return f.Depth == 0 ? 2 : 3;
        }

        static int OfficialBucket(in DiscoveredPackageFile f)
        {
            if (!f.InCreators) return f.Depth == 0 ? 0 : 1;
            return f.Depth <= 1 ? 2 : 3;
        }

        static bool HasLegacyCreatorSidecar(in DiscoveredPackageFile file)
        {
            if (!IsValidDynamicId(file.Stem) ||
                string.Equals(file.Stem, "catalog", StringComparison.OrdinalIgnoreCase))
                return false;
            try { return File.Exists(Path.ChangeExtension(file.FullPath, ".json")); }
            catch { return false; }
        }

        static PackageHeaderKind GetHeader(
            in DiscoveredPackageFile file,
            Dictionary<string, PackageHeaderKind> headerCache)
        {
            if (headerCache != null && headerCache.TryGetValue(file.NormalizedPath, out var cached))
                return cached;
            var kind = PeekHeader(file.FullPath);
            if (headerCache != null) headerCache[file.NormalizedPath] = kind;
            return kind;
        }

        static bool MatchesOfficialName(string stem, in OfficialSceneDescriptor scene, out bool exactId, out bool exactTitle, out bool copyMatch)
        {
            exactId = string.Equals(stem, scene.Id, StringComparison.OrdinalIgnoreCase);
            string trimmedTitle = scene.Title.Trim();
            exactTitle = trimmedTitle.Length > 0 &&
                string.Equals(stem.Trim(), trimmedTitle, StringComparison.OrdinalIgnoreCase);
            copyMatch = false;
            if (!exactId && !exactTitle)
            {
                string stripped = StripCopySuffix(stem);
                if (stripped.Length > 0)
                {
                    copyMatch = string.Equals(stripped, scene.Id, StringComparison.OrdinalIgnoreCase) ||
                        (trimmedTitle.Length > 0 && string.Equals(stripped, trimmedTitle, StringComparison.OrdinalIgnoreCase));
                }
            }
            return exactId || exactTitle || copyMatch;
        }

        public static DiscoveredPackageFile? ResolveOfficialFile(
            string root,
            IReadOnlyList<DiscoveredPackageFile> officialOrdered,
            in OfficialSceneDescriptor target,
            IReadOnlyList<OfficialSceneDescriptor> allOfficialScenes = null,
            Dictionary<string, PackageHeaderKind> headerCache = null,
            Dictionary<string, string> shaCache = null)
        {
            if (string.IsNullOrEmpty(target.Id)) return null;
            if (officialOrdered == null)
                officialOrdered = OrderForOfficialDiscovery(EnumeratePackages(root));
            if (officialOrdered.Count == 0) return null;

            DiscoveredPackageFile? best = null;
            int bestTier = int.MaxValue;

            for (int i = 0; i < officialOrdered.Count; i++)
            {
                var file = officialOrdered[i];
                var kind = GetHeader(file, headerCache);
                if (kind == PackageHeaderKind.CreatorPacked) continue;

                if (!MatchesOfficialName(file.Stem, target, out bool exactId, out bool exactTitle, out bool copyMatch))
                    continue;

                int tier;
                if (kind == PackageHeaderKind.UnityFS)
                {
                    if (exactId) tier = 1;
                    else if (exactTitle) tier = 2;
                    else if (copyMatch && !HasLegacyCreatorSidecar(file)) tier = 3;
                    else continue;
                }
                else
                {
                    if (exactId || exactTitle) tier = 5;
                    else continue;
                }

                if (tier < bestTier)
                {
                    bestTier = tier;
                    best = file;
                    if (bestTier == 1) return best;
                }
            }

            if (bestTier <= 3) return best;

            // Tier 4: content-hash fallback for arbitrarily renamed official bundles
            // when the catalog pins a unique sha256 + byte length.
            if (target.ExpectedBytes > 0 && IsValidSha256(target.ExpectedSha256) &&
                !HasDuplicateOfficialDigest(target, allOfficialScenes))
            {
                for (int i = 0; i < officialOrdered.Count; i++)
                {
                    var file = officialOrdered[i];
                    if (file.Length != target.ExpectedBytes) continue;
                    var kind = GetHeader(file, headerCache);
                    if (kind != PackageHeaderKind.UnityFS) continue;
                    if (HasLegacyCreatorSidecar(file)) continue;
                    if (MatchesAnotherOfficialByName(file.Stem, target.Id, allOfficialScenes)) continue;

                    string digest;
                    if (shaCache != null && shaCache.TryGetValue(file.NormalizedPath, out var cachedDigest))
                    {
                        digest = cachedDigest;
                    }
                    else
                    {
                        try { digest = ComputeSha256(file.FullPath); }
                        catch { continue; }
                        if (shaCache != null) shaCache[file.NormalizedPath] = digest;
                    }

                    if (string.Equals(digest, target.ExpectedSha256, StringComparison.Ordinal))
                        return file;
                }
            }

            return best;
        }

        static bool HasDuplicateOfficialDigest(in OfficialSceneDescriptor target, IReadOnlyList<OfficialSceneDescriptor> all)
        {
            if (all == null) return false;
            int matches = 0;
            for (int i = 0; i < all.Count; i++)
            {
                if (string.Equals(all[i].ExpectedSha256, target.ExpectedSha256, StringComparison.Ordinal))
                {
                    if (++matches > 1) return true;
                }
            }
            return false;
        }

        static bool MatchesAnotherOfficialByName(string stem, string selfId, IReadOnlyList<OfficialSceneDescriptor> all)
        {
            if (all == null) return false;
            for (int i = 0; i < all.Count; i++)
            {
                var other = all[i];
                if (string.Equals(other.Id, selfId, StringComparison.OrdinalIgnoreCase)) continue;
                if (MatchesOfficialName(stem, other, out _, out _, out _)) return true;
            }
            return false;
        }
    }
}

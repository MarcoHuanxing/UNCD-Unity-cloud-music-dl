using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace NCMDownloader
{
    public static class NCMVersion
    {
        public const string Semver = "1.0.0";
        public const string ExportSchema = "vams.bake/1";
    }

    public enum NCMTargetType
    {
        Auto     = 0,
        Song     = 1,
        Playlist = 2,
        Album    = 3,
        Artist   = 4,
    }

    public enum NCMSearchType
    {
        Song     = 1,
        Album    = 10,
        Playlist = 1000,
    }

    public enum NCMAudioQuality
    {
        ExHigh   = 0, // 320 kbps
        Higher   = 1, // 192 kbps
        Standard = 2, // 128 kbps
        Lossless = 3, // FLAC
    }

    public enum NCMDownloadState
    {
        Pending   = 0,
        Done      = 1,
        TrialOnly = 2,
        Failed    = 3,
        Skipped   = 4,
    }

    public enum NCMExportLayout
    {
        Stacked = 0,
        Inline  = 1,
    }

    public enum NCMExportSpectrumStyle
    {
        PillBars   = 0,
        FluidWave  = 1,
        MirrorBars = 2,
    }

    [Serializable]
    public class NCMTrackEntry
    {
        public bool selected = true;
        public long songId;
        public string songKey = string.Empty;
        public string title = string.Empty;
        public string artist = string.Empty;
        public string album = string.Empty;
        public int durationMs;
        public string coverUrl = string.Empty;
        public int fee; // 0/8=free, 1=VIP, 4=paid album

        // Populated during or after download / local scan
        public string localAudioAssetPath = string.Empty;
        public string localCoverAssetPath = string.Empty;
        public string localLrcPrimaryAssetPath = string.Empty;
        public string localLrcSecondaryAssetPath = string.Empty;
        public NCMDownloadState state = NCMDownloadState.Pending;
        public string statusNote = string.Empty;

        public string DurationText
        {
            get
            {
                int sec = Mathf.Max(0, durationMs / 1000);
                return string.Format("{0}:{1:D2}", sec / 60, sec % 60);
            }
        }
    }

    [Serializable]
    public class NCMDownloadSettings
    {
        public string packName = "MyMusicPack";
        public string outputFolderAsset = "Assets/Music/MyMusicPack";

        public NCMAudioQuality quality = NCMAudioQuality.ExHigh;
        public bool fallbackLowerQuality = true;
        public bool fallbackOuterMp3 = true;

        public bool downloadAudio = true;
        public bool downloadCover = true;
        public int coverSize = 512; // 0 = original size
        public bool downloadLyrics = true;
        public bool downloadTranslatedLyrics = true;
        public bool overwriteExisting = false;

        // Unity import tuning
        public bool setDecompressOnLoad = true;
        public bool optimizeCoverImport = true;

        // Player pack export defaults (compatible with vams.bake/1 JSON schema)
        public bool autoExportPackJson = true;
        public bool alsoWriteToVAMSConfigs = true;
        public int splitMaxSongsPerPack = 0; // 0 = single pack; 8 = split by 8 songs
        public string fontAssetPath = string.Empty;
        public string digitFontAssetPath = string.Empty;
        public NCMExportLayout bilingualLayout = NCMExportLayout.Stacked;
        public NCMExportSpectrumStyle spectrumStyle = NCMExportSpectrumStyle.FluidWave;
        public int spectrumBands = 26;
        public int maxCharsPerLine = 18;
        public float tailSeconds = 6f;
        public bool keepEmptyLines = true;
        public bool atlasCompress = true;

        // Optional external codezjx/netease-cloud-music-dl (`ncm` CLI) integration
        public string externalNcmExecutable = "ncm";
    }

    public static class NCMPaths
    {
        public const string DefaultPlayerConfigsDir = "Assets/VAMS/Configs";

        public static string ToAbsolute(string assetOrAbsPath)
        {
            if (string.IsNullOrEmpty(assetOrAbsPath)) return assetOrAbsPath;
            if (assetOrAbsPath.Length >= 2 && assetOrAbsPath[1] == ':') return assetOrAbsPath;
            if (assetOrAbsPath.StartsWith("\\\\") || assetOrAbsPath.StartsWith("//")) return assetOrAbsPath;

            string norm = assetOrAbsPath.Replace('\\', '/');
            string projectRoot = Directory.GetParent(Application.dataPath).FullName;
            if (norm.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) ||
                norm.Equals("Assets", StringComparison.OrdinalIgnoreCase))
            {
                string rel = norm.Substring("Assets".Length).TrimStart('/');
                return Path.Combine(projectRoot, "Assets", rel.Replace('/', Path.DirectorySeparatorChar));
            }
            return Path.Combine(projectRoot, norm.Replace('/', Path.DirectorySeparatorChar));
        }

        public static string ToAssetPath(string absolutePath)
        {
            if (string.IsNullOrEmpty(absolutePath)) return absolutePath;
            string norm = absolutePath.Replace('\\', '/');
            string root = Directory.GetParent(Application.dataPath).FullName.Replace('\\', '/');
            if (norm.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
                return norm.Substring(root.Length + 1);
            return absolutePath;
        }

        public static string EnsureAssetFolder(string assetFolderPath)
        {
            if (string.IsNullOrEmpty(assetFolderPath)) return assetFolderPath;
            string norm = ToAssetPath(assetFolderPath).Replace('\\', '/').TrimEnd('/');
            if (norm.Length == 0) return norm;

            if (!norm.StartsWith("Assets", StringComparison.OrdinalIgnoreCase))
            {
                Directory.CreateDirectory(ToAbsolute(norm));
                return norm;
            }

            string[] parts = norm.Split('/');
            string cur = parts[0];
            for (int i = 1; i < parts.Length; i++)
            {
                if (string.IsNullOrEmpty(parts[i])) continue;
                string next = cur + "/" + parts[i];
                if (!AssetDatabase.IsValidFolder(next))
                {
                    string guid = AssetDatabase.CreateFolder(cur, parts[i]);
                    if (string.IsNullOrEmpty(guid))
                        Directory.CreateDirectory(ToAbsolute(next));
                }
                cur = next;
            }
            return cur;
        }

        /// <summary>
        /// Sanitizes a title/artist into a filesystem-safe filename (preserving CJK characters).
        /// </summary>
        public static string SanitizeFileName(string raw, string fallback = "Track")
        {
            if (string.IsNullOrEmpty(raw)) return fallback;
            char[] invalid = Path.GetInvalidFileNameChars();
            var invalidSet = new HashSet<char>(invalid);
            var sb = new StringBuilder(raw.Length);
            foreach (char c in raw)
            {
                if (invalidSet.Contains(c) || c == '/' || c == '\\' || c == ':' || c == '*' ||
                    c == '?' || c == '"' || c == '<' || c == '>' || c == '|')
                {
                    sb.Append('_');
                }
                else if (char.IsControl(c))
                {
                    continue;
                }
                else
                {
                    sb.Append(c);
                }
            }
            string s = sb.ToString().Trim().Trim('.');
            if (s.Length == 0) s = fallback;
            if (s.Length > 72) s = s.Substring(0, 72).Trim();
            return s;
        }

        /// <summary>
        /// Builds a clean ASCII-only songKey suitable for Animator states & parameter names.
        /// </summary>
        public static string BuildSafeSongKey(string title, long songId, int fallbackIndex, HashSet<string> usedKeys)
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrEmpty(title))
            {
                foreach (char c in title)
                {
                    if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                        (c >= '0' && c <= '9') || c == '_' || c == '-')
                    {
                        sb.Append(c);
                    }
                    else if (c == ' ' && sb.Length > 0 && sb[sb.Length - 1] != '_')
                    {
                        sb.Append('_');
                    }
                }
            }

            string candidate = sb.ToString().Trim('_');
            if (candidate.Length < 2)
                candidate = songId > 0 ? "NCM_" + songId : "Song_" + fallbackIndex;
            if (candidate.Length > 36)
                candidate = candidate.Substring(0, 36).Trim('_');

            if (usedKeys != null)
            {
                string unique = candidate;
                int suffix = 2;
                while (!usedKeys.Add(unique))
                {
                    unique = candidate + "_" + suffix;
                    suffix++;
                }
                return unique;
            }
            return candidate;
        }

        public static string SafePackSlug(string raw, string fallback = "MusicPack")
        {
            if (string.IsNullOrEmpty(raw)) return fallback;
            var sb = new StringBuilder(raw.Length);
            foreach (char c in raw)
            {
                if (char.IsLetterOrDigit(c) || c == '-' || c == '_') sb.Append(c);
                else if (c == ' ' || c == '.') sb.Append('_');
            }
            string s = sb.ToString().Trim('_');
            if (s.Length == 0) s = fallback;
            if (s.Length > 40) s = s.Substring(0, 40);
            return s;
        }

        /// <summary>
        /// Matches FNV-1a profile packId derivation for vams.bake/1 JSON profiles.
        /// </summary>
        public static string DerivePackId(string targetAssetPath)
        {
            string norm = (targetAssetPath ?? string.Empty).Replace('\\', '/');
            string slug = SafePackSlug(Path.GetFileNameWithoutExtension(norm), "CustomPack");
            uint hash = 2166136261u;
            string upper = norm.ToUpperInvariant();
            unchecked
            {
                for (int i = 0; i < upper.Length; i++)
                {
                    hash ^= upper[i];
                    hash *= 16777619u;
                }
            }
            return slug + "_" + hash.ToString("x8");
        }
    }
}

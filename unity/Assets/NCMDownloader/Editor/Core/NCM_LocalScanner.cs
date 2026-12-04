using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace NCMDownloader
{
    /// <summary>
    /// Scans local audio folders (e.g. MP3 files created by codezjx/netease-cloud-music-dl `ncm` CLI),
    /// unpacks embedded ID3v2 covers, matches LRC / translated LRC files, and builds track entries.
    /// </summary>
    public static class NCMLocalScanner
    {
        private static readonly HashSet<string> AudioExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mp3", ".wav", ".ogg", ".flac", ".aiff", ".aif"
        };

        private static readonly string[] CoverExtensions = { ".jpg", ".jpeg", ".png", ".webp" };

        public static List<NCMTrackEntry> ScanFolder(
            string folderAssetPath,
            bool extractEmbeddedCovers,
            bool overwriteExtractedCovers,
            List<string> logs)
        {
            var results = new List<NCMTrackEntry>();
            string absFolder = NCMPaths.ToAbsolute(folderAssetPath);
            if (string.IsNullOrEmpty(absFolder) || !Directory.Exists(absFolder))
            {
                logs?.Add("目录不存在: " + folderAssetPath);
                return results;
            }

            string coversDir = Path.Combine(absFolder, "Covers");
            var usedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string[] files = Directory.GetFiles(absFolder, "*.*", SearchOption.TopDirectoryOnly);
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);

            // Index LRC & cover files in folder and Covers/ / Lyrics/ subfolders for fuzzy matching
            var lrcFiles = CollectFilesByExt(absFolder, new[] { ".lrc" });
            var imgFiles = CollectFilesByExt(absFolder, CoverExtensions);

            int index = 0;
            foreach (string audioAbs in files)
            {
                string ext = Path.GetExtension(audioAbs);
                if (!AudioExtensions.Contains(ext)) continue;
                index++;

                string fileStem = Path.GetFileNameWithoutExtension(audioAbs);
                string cleanStem = StripKnownPrefixes(fileStem);

                var id3 = ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase)
                    ? NCMId3Extractor.ReadMp3Metadata(audioAbs)
                    : new NCMId3Metadata();

                string title = !string.IsNullOrEmpty(id3.title) ? id3.title : GuessTitleFromStem(cleanStem);
                string artist = !string.IsNullOrEmpty(id3.artist) ? id3.artist : GuessArtistFromStem(cleanStem);

                string coverAbs = FindBestMatch(imgFiles, fileStem, cleanStem, title);
                if (extractEmbeddedCovers && id3.HasCover &&
                    (string.IsNullOrEmpty(coverAbs) || overwriteExtractedCovers))
                {
                    Directory.CreateDirectory(coversDir);
                    string coverName = NCMPaths.SanitizeFileName(cleanStem, "Cover_" + index) + id3.coverExt;
                    coverAbs = Path.Combine(coversDir, coverName);
                    File.WriteAllBytes(coverAbs, id3.coverBytes);
                    logs?.Add($"已从 ID3 解包封面: {Path.GetFileName(audioAbs)} -> Covers/{coverName}");
                }

                string lrcPrimaryAbs = FindBestLrcMatch(lrcFiles, fileStem, cleanStem, title, wantTranslated: false);
                string lrcTransAbs = FindBestLrcMatch(lrcFiles, fileStem, cleanStem, title, wantTranslated: true);

                var entry = new NCMTrackEntry
                {
                    selected = true,
                    songId = 0,
                    songKey = NCMPaths.BuildSafeSongKey(title, 0, index, usedKeys),
                    title = title,
                    artist = artist,
                    album = id3.album,
                    localAudioAssetPath = NCMPaths.ToAssetPath(audioAbs).Replace('\\', '/'),
                    localCoverAssetPath = string.IsNullOrEmpty(coverAbs) ? string.Empty : NCMPaths.ToAssetPath(coverAbs).Replace('\\', '/'),
                    localLrcPrimaryAssetPath = string.IsNullOrEmpty(lrcPrimaryAbs) ? string.Empty : NCMPaths.ToAssetPath(lrcPrimaryAbs).Replace('\\', '/'),
                    localLrcSecondaryAssetPath = string.IsNullOrEmpty(lrcTransAbs) ? string.Empty : NCMPaths.ToAssetPath(lrcTransAbs).Replace('\\', '/'),
                    state = NCMDownloadState.Done,
                    statusNote = id3.HasCover ? "ID3已解包" : (string.IsNullOrEmpty(coverAbs) ? "无封面" : "已匹配封面"),
                };
                results.Add(entry);
            }

            logs?.Add($"本地扫描完成，共发现 {results.Count} 首音频。");
            return results;
        }

        public static int RunExternalNcmCli(
            string ncmExecutable,
            string argumentMode, // "-s", "-p", "-a", "-h"
            string targetIdOrUrl,
            string outputFolderAbs,
            out string outputLog)
        {
            outputLog = string.Empty;
            if (string.IsNullOrWhiteSpace(ncmExecutable))
            {
                outputLog = "未设置 ncm 可执行文件路径。";
                return -1;
            }

            Directory.CreateDirectory(outputFolderAbs);
            string safeTarget = (targetIdOrUrl ?? string.Empty).Replace("\"", string.Empty);
            string safeDir = outputFolderAbs.Replace("\"", string.Empty);
            string args = string.Format("{0} \"{1}\" -o \"{2}\"", argumentMode, safeTarget, safeDir);

            var psi = new ProcessStartInfo
            {
                FileName = ncmExecutable.Trim(),
                Arguments = args,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };

            using (var proc = Process.Start(psi))
            {
                if (proc == null)
                {
                    outputLog = "启动外部 ncm 进程失败。";
                    return -1;
                }
                string stdout = proc.StandardOutput.ReadToEnd();
                string stderr = proc.StandardError.ReadToEnd();
                proc.WaitForExit(180000);
                outputLog = (stdout + "\n" + stderr).Trim();
                return proc.ExitCode;
            }
        }

        private static List<string> CollectFilesByExt(string rootAbs, string[] exts)
        {
            var list = new List<string>();
            var extSet = new HashSet<string>(exts, StringComparer.OrdinalIgnoreCase);
            foreach (string f in Directory.GetFiles(rootAbs, "*.*", SearchOption.AllDirectories))
            {
                if (extSet.Contains(Path.GetExtension(f)))
                    list.Add(f);
            }
            list.Sort(StringComparer.OrdinalIgnoreCase);
            return list;
        }

        private static string FindBestMatch(List<string> candidates, string rawStem, string cleanStem, string title)
        {
            string normRaw = NormalizeToken(rawStem);
            string normClean = NormalizeToken(cleanStem);
            string normTitle = NormalizeToken(title);

            foreach (string c in candidates)
            {
                string cStem = Path.GetFileNameWithoutExtension(c);
                string cn = NormalizeToken(cStem);
                if (cn == normRaw || cn == normClean) return c;
                if (!string.IsNullOrEmpty(normTitle) && NormalizeToken(StripKnownPrefixes(cStem)) == normTitle)
                    return c;
            }
            if (!string.IsNullOrEmpty(normTitle) && normTitle.Length >= 2)
            {
                foreach (string c in candidates)
                {
                    string cn = NormalizeToken(Path.GetFileNameWithoutExtension(c));
                    if (cn.Contains(normTitle) || normTitle.Contains(cn)) return c;
                }
            }
            return string.Empty;
        }

        private static string FindBestLrcMatch(
            List<string> candidates,
            string rawStem,
            string cleanStem,
            string title,
            bool wantTranslated)
        {
            string normClean = NormalizeToken(cleanStem);
            string normTitle = NormalizeToken(title);

            foreach (string c in candidates)
            {
                string fn = Path.GetFileName(c).ToLowerInvariant();
                bool isTr = fn.EndsWith(".tr.lrc") || fn.EndsWith("_tr.lrc") || fn.Contains("翻译");
                if (isTr != wantTranslated) continue;

                string stem = Path.GetFileNameWithoutExtension(c);
                if (stem.EndsWith(".tr", StringComparison.OrdinalIgnoreCase) ||
                    stem.EndsWith("_tr", StringComparison.OrdinalIgnoreCase))
                {
                    stem = stem.Substring(0, stem.Length - 3);
                }

                string cn = NormalizeToken(stem);
                if (cn == normClean || cn == NormalizeToken(rawStem)) return c;
                if (!string.IsNullOrEmpty(normTitle) && NormalizeToken(StripKnownPrefixes(stem)) == normTitle)
                    return c;
                if (!string.IsNullOrEmpty(normTitle) && normTitle.Length >= 2 &&
                    (cn.StartsWith(normTitle, StringComparison.OrdinalIgnoreCase) || cn == normTitle))
                {
                    return c;
                }
            }
            return string.Empty;
        }

        private static string StripKnownPrefixes(string stem)
        {
            string s = stem ?? string.Empty;
            if (s.StartsWith("正在播放_", StringComparison.Ordinal))
                s = s.Substring("正在播放_".Length).Trim();
            // Strip leading index prefix like "01_"
            int i = 0;
            while (i < s.Length && char.IsDigit(s[i])) i++;
            if (i > 0 && i < s.Length && (s[i] == '_' || s[i] == '.' || s[i] == '-'))
                s = s.Substring(i + 1).Trim();
            return s;
        }

        private static string GuessTitleFromStem(string cleanStem)
        {
            int dash = cleanStem.IndexOf(" - ", StringComparison.Ordinal);
            if (dash > 0) return cleanStem.Substring(0, dash).Trim();
            dash = cleanStem.IndexOf('-');
            if (dash > 0) return cleanStem.Substring(0, dash).Trim();
            return cleanStem;
        }

        private static string GuessArtistFromStem(string cleanStem)
        {
            int dash = cleanStem.IndexOf(" - ", StringComparison.Ordinal);
            if (dash > 0) return cleanStem.Substring(dash + 3).Trim();
            dash = cleanStem.LastIndexOf('-');
            if (dash > 0 && dash + 1 < cleanStem.Length) return cleanStem.Substring(dash + 1).Trim();
            return string.Empty;
        }

        private static string NormalizeToken(string s)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
            {
                if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            }
            return sb.ToString();
        }
    }
}

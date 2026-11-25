using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace NCMDownloader
{
    /// <summary>
    /// Configures Unity asset importers and builds ready-to-bake JSON pack profiles
    /// compatible with the vams.bake/1 schema without any compile-time dependency.
    /// </summary>
    public static class NCMPackExporter
    {
        public static List<string> ExportPacks(
            IList<NCMTrackEntry> tracks,
            NCMDownloadSettings settings,
            List<string> logs)
        {
            var exportedPaths = new List<string>();
            if (tracks == null || tracks.Count == 0 || settings == null)
                return exportedPaths;

            var usable = new List<NCMTrackEntry>();
            foreach (var t in tracks)
            {
                if (t == null || !t.selected) continue;
                if (string.IsNullOrEmpty(t.localAudioAssetPath)) continue;
                usable.Add(t);
            }

            if (usable.Count == 0)
            {
                logs?.Add("没有可导出配置的已下载音频曲目。");
                return exportedPaths;
            }

            ConfigureUnityImporters(usable, settings, logs);

            string safePack = NCMPaths.SafePackSlug(settings.packName, "MusicPack");
            string folderAsset = NCMPaths.EnsureAssetFolder(settings.outputFolderAsset);
            bool writeToPlayerConfigs = settings.alsoWriteToVAMSConfigs &&
                                        Directory.Exists(NCMPaths.ToAbsolute("Assets/VAMS"));
            if (writeToPlayerConfigs)
                NCMPaths.EnsureAssetFolder(NCMPaths.DefaultPlayerConfigsDir);

            int chunkSize = settings.splitMaxSongsPerPack > 0 ? settings.splitMaxSongsPerPack : usable.Count;
            int totalChunks = Mathf.CeilToInt(usable.Count / (float)chunkSize);

            var usedSongKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            for (int chunkIdx = 0; chunkIdx < totalChunks; chunkIdx++)
            {
                int start = chunkIdx * chunkSize;
                int count = Math.Min(chunkSize, usable.Count - start);
                string packFileBase = totalChunks > 1 ? $"{safePack}_P{chunkIdx + 1}" : safePack;

                string localJsonAsset = folderAsset + "/" + packFileBase + ".json";
                string playerConfigAsset = NCMPaths.DefaultPlayerConfigsDir + "/" + packFileBase + ".json";
                string primaryTargetForId = writeToPlayerConfigs ? playerConfigAsset : localJsonAsset;

                var songObjects = new List<object>(count);
                for (int i = 0; i < count; i++)
                {
                    var t = usable[start + i];
                    string songKey = !string.IsNullOrEmpty(t.songKey)
                        ? t.songKey
                        : NCMPaths.BuildSafeSongKey(t.title, t.songId, start + i + 1, usedSongKeys);
                    if (!string.IsNullOrEmpty(t.songKey))
                        songKey = EnsureUniqueKey(t.songKey, usedSongKeys);

                    songObjects.Add(BuildSongDict(t, songKey, settings));
                }

                var root = new Dictionary<string, object>
                {
                    ["schema"] = NCMVersion.ExportSchema,
                    ["packId"] = NCMPaths.DerivePackId(primaryTargetForId),
                    ["packName"] = packFileBase,
                    ["songs"] = songObjects,
                };

                string jsonText = NCMJson.Stringify(root, true, 4);
                File.WriteAllText(NCMPaths.ToAbsolute(localJsonAsset), jsonText, new UTF8Encoding(false));
                exportedPaths.Add(localJsonAsset);
                logs?.Add("已生成曲包配置: " + localJsonAsset);

                if (writeToPlayerConfigs)
                {
                    File.WriteAllText(NCMPaths.ToAbsolute(playerConfigAsset), jsonText, new UTF8Encoding(false));
                    if (!exportedPaths.Contains(playerConfigAsset))
                        exportedPaths.Add(playerConfigAsset);
                    logs?.Add("已同步至播放器配置目录: " + playerConfigAsset);
                }
            }

            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
            return exportedPaths;
        }

        public static void ConfigureUnityImporters(
            IList<NCMTrackEntry> tracks,
            NCMDownloadSettings settings,
            List<string> logs)
        {
            if (tracks == null) return;

            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

            foreach (var t in tracks)
            {
                if (t == null) continue;

                if (settings.setDecompressOnLoad &&
                    !string.IsNullOrEmpty(t.localAudioAssetPath) &&
                    t.localAudioAssetPath.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                {
                    var ai = AssetImporter.GetAtPath(t.localAudioAssetPath) as AudioImporter;
                    if (ai != null)
                    {
                        var sample = ai.defaultSampleSettings;
                        bool dirty = false;
                        if (ai.loadInBackground)
                        {
                            ai.loadInBackground = false;
                            dirty = true;
                        }
                        if (sample.loadType != AudioClipLoadType.DecompressOnLoad)
                        {
                            sample.loadType = AudioClipLoadType.DecompressOnLoad;
                            ai.defaultSampleSettings = sample;
                            dirty = true;
                        }
                        if (dirty) ai.SaveAndReimport();
                    }
                }

                if (settings.optimizeCoverImport &&
                    !string.IsNullOrEmpty(t.localCoverAssetPath) &&
                    t.localCoverAssetPath.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                {
                    var ti = AssetImporter.GetAtPath(t.localCoverAssetPath) as TextureImporter;
                    if (ti != null)
                    {
                        bool dirty = false;
                        int targetMax = settings.coverSize > 0 ? Mathf.Clamp(settings.coverSize, 256, 2048) : 1024;
                        if (ti.mipmapEnabled) { ti.mipmapEnabled = false; dirty = true; }
                        if (ti.maxTextureSize != targetMax) { ti.maxTextureSize = targetMax; dirty = true; }
                        if (ti.textureCompression != TextureImporterCompression.Compressed)
                        {
                            ti.textureCompression = TextureImporterCompression.Compressed;
                            dirty = true;
                        }
                        if (dirty) ti.SaveAndReimport();
                    }
                }
            }

            logs?.Add("已完成音频 (DecompressOnLoad) 与封面纹理导入设置。");
        }

        public static void AutoDetectProjectFonts(NCMDownloadSettings settings)
        {
            if (settings == null) return;
            string[] guids = AssetDatabase.FindAssets("t:Font");
            if (guids == null || guids.Length == 0) return;

            string first = string.Empty;
            string preferredCjk = string.Empty;
            string preferredDigit = string.Empty;

            foreach (string g in guids)
            {
                string path = AssetDatabase.GUIDToAssetPath(g);
                if (string.IsNullOrEmpty(path)) continue;
                string ext = Path.GetExtension(path).ToLowerInvariant();
                if (ext != ".ttf" && ext != ".otf") continue;

                if (string.IsNullOrEmpty(first)) first = path;
                string fn = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();

                if (fn.Contains("misans") || fn.Contains("noto") || fn.Contains("pingfang") || fn.Contains("sourcehans"))
                {
                    if (string.IsNullOrEmpty(preferredDigit)) preferredDigit = path;
                    if (string.IsNullOrEmpty(preferredCjk)) preferredCjk = path;
                }
                else if (fn.Contains("萝莉") || fn.Contains("sans") || fn.Contains("黑") || fn.Contains("yahei"))
                {
                    if (string.IsNullOrEmpty(preferredCjk)) preferredCjk = path;
                }
            }

            if (string.IsNullOrEmpty(settings.fontAssetPath))
                settings.fontAssetPath = !string.IsNullOrEmpty(preferredCjk) ? preferredCjk : first;
            if (string.IsNullOrEmpty(settings.digitFontAssetPath))
                settings.digitFontAssetPath = !string.IsNullOrEmpty(preferredDigit) ? preferredDigit : settings.fontAssetPath;
        }

        private static Dictionary<string, object> BuildSongDict(
            NCMTrackEntry t,
            string songKey,
            NCMDownloadSettings settings)
        {
            bool isWav = string.Equals(
                Path.GetExtension(t.localAudioAssetPath),
                ".wav",
                StringComparison.OrdinalIgnoreCase);

            var spectrum = new Dictionary<string, object>
            {
                ["bands"] = Mathf.Clamp(settings.spectrumBands, 6, 48),
                ["fps"] = 24.0,
                ["fftSize"] = 2048,
                ["hopSize"] = 1024,
                ["floorDb"] = -62.0,
                ["ceilingDb"] = -6.0,
                ["attack"] = 0.58,
                ["release"] = 0.18,
                ["gain"] = 1.05,
                ["falloff"] = 0.45,
                ["maxTextureWidth"] = 8192,
            };

            return new Dictionary<string, object>
            {
                ["songKey"] = songKey,
                ["title"] = t.title ?? string.Empty,
                ["artist"] = t.artist ?? string.Empty,
                ["audioPath"] = t.localAudioAssetPath ?? string.Empty,
                ["coverArtPath"] = t.localCoverAssetPath ?? string.Empty,
                ["decode"] = isWav ? 0 : 1,
                ["audioOffsetMs"] = 0.0,
                ["lrcPathPrimary"] = t.localLrcPrimaryAssetPath ?? string.Empty,
                ["lrcPathSecondary"] = t.localLrcSecondaryAssetPath ?? string.Empty,
                ["layout"] = (int)settings.bilingualLayout,
                ["fontAssetPath"] = settings.fontAssetPath ?? string.Empty,
                ["digitFontAssetPath"] = settings.digitFontAssetPath ?? string.Empty,
                ["maxCharsPerLine"] = Mathf.Clamp(settings.maxCharsPerLine, 0, 32),
                ["tailSeconds"] = Mathf.Max(0f, settings.tailSeconds),
                ["keepEmptyLines"] = settings.keepEmptyLines,
                ["spectrum"] = spectrum,
                ["style"] = (int)settings.spectrumStyle,
                ["history"] = 0.02,
                ["glyphAtlasSize"] = 1024,
                ["glyphCell"] = 64,
                ["glyphPadding"] = 8,
                ["atlasCompress"] = settings.atlasCompress,
            };
        }

        private static string EnsureUniqueKey(string candidate, HashSet<string> usedKeys)
        {
            string unique = NCMPaths.BuildSafeSongKey(candidate, 0, 1, null);
            string baseKey = unique;
            int idx = 2;
            while (!usedKeys.Add(unique))
            {
                unique = baseKey + "_" + idx;
                idx++;
            }
            return unique;
        }
    }
}

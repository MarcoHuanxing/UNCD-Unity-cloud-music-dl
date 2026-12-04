using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace NCMDownloader
{
    public class NCMDownloaderWindow : EditorWindow
    {
        private NCMDownloadSettings _settings = new NCMDownloadSettings();
        private readonly List<NCMTrackEntry> _queue = new List<NCMTrackEntry>();
        private readonly List<NCMSearchResultItem> _searchResults = new List<NCMSearchResultItem>();
        private readonly List<string> _logs = new List<string>();
        private readonly List<string> _lastExportedConfigs = new List<string>();

        private int _activeTab;
        private static readonly string[] Tabs = { "获取曲目", "队列与导出", "本地整理 / ncm", "设置与日志" };

        private string _linkInput = string.Empty;
        private NCMTargetType _hintType = NCMTargetType.Auto;
        private string _searchKeyword = string.Empty;
        private NCMSearchType _searchType = NCMSearchType.Song;

        private string _localScanFolder = "Assets/Music";
        private bool _extractId3Covers = true;
        private bool _overwriteExtractedCovers = false;

        private string _musicU = string.Empty;
        private string _accountNickname = string.Empty;
        private int _accountVipType;
        private bool _showCookieField;
        private bool _showManualCookie;
        private bool _showAdvancedExport;

        // QR code login session state (independent from download queue busy state)
        private CancellationTokenSource _qrCts;
        private bool _qrActive;
        private bool _qrExpired;
        private string _qrStatusText = string.Empty;
        private Texture2D _qrTexture;

        private int _selectedQueueIndex = -1;
        private Vector2 _mainScroll;
        private Vector2 _searchScroll;
        private Vector2 _queueScroll;
        private Vector2 _logScroll;

        // Background task coordination (never touch UnityEngine/Editor API inside Task)
        private readonly object _asyncLock = new object();
        private CancellationTokenSource _cts;
        private bool _isBusy;
        private string _busyLabel = string.Empty;
        private float _busyProgress;
        private readonly Queue<Action> _mainThreadActions = new Queue<Action>();

        private const string PrefsSettingsKey = "NCMDownloader_Settings_v1";
        private const string PrefsCookieKey = "NCMDownloader_Cookie_v1";
        private const string PrefsAccountNickKey = "NCMDownloader_AccountNick_v1";
        private const string PrefsAccountVipKey = "NCMDownloader_AccountVip_v1";

        [MenuItem("Tools/VAMS/Music Downloader", false, 30)]
        public static void Open()
        {
            var win = GetWindow<NCMDownloaderWindow>("VAMS 音乐下载器");
            win.minSize = new Vector2(680f, 540f);
            win.Show();
        }

        private void OnEnable()
        {
            LoadPrefs();
            if (string.IsNullOrEmpty(_settings.fontAssetPath) && string.IsNullOrEmpty(_settings.digitFontAssetPath))
                NCMPackExporter.AutoDetectProjectFonts(_settings);
            EditorApplication.update += PollMainThreadActions;
        }

        private void OnDisable()
        {
            CancelQrLogin(clearStatus: true);
            EditorApplication.update -= PollMainThreadActions;
            SavePrefs();
        }

        private void OnDestroy()
        {
            CancelQrLogin(clearStatus: true);
            _cts?.Cancel();
            _cts?.Dispose();
            _cts = null;
        }

        private void PollMainThreadActions()
        {
            bool ran = false;
            lock (_asyncLock)
            {
                while (_mainThreadActions.Count > 0)
                {
                    var act = _mainThreadActions.Dequeue();
                    try { act?.Invoke(); }
                    catch (Exception ex) { AddLog("ERROR: " + ex.Message); }
                    ran = true;
                }
            }
            if (ran || _isBusy) Repaint();
        }

        private void OnGUI()
        {
            float prevLabel = EditorGUIUtility.labelWidth;
            EditorGUIUtility.labelWidth = Mathf.Clamp(position.width * 0.36f, 140f, 220f);
            try
            {
                DrawHeader();
                EditorGUILayout.Space(4f);
                _activeTab = GUILayout.Toolbar(_activeTab, Tabs, GUILayout.Height(26f));
                EditorGUILayout.Space(6f);

                _mainScroll = EditorGUILayout.BeginScrollView(_mainScroll);
                switch (_activeTab)
                {
                    case 0: DrawFetchTab(); break;
                    case 1: DrawQueueAndExportTab(); break;
                    case 2: DrawLocalAndCliTab(); break;
                    case 3: DrawSettingsAndLogsTab(); break;
                }
                EditorGUILayout.EndScrollView();

                DrawFooterBar();
            }
            finally
            {
                EditorGUIUtility.labelWidth = prevLabel;
            }
        }

        // -----------------------------------------------------------------
        // Header & Footer
        // -----------------------------------------------------------------

        private void DrawHeader()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField("VAMS · 网易云音乐下载器 (独立模块)", EditorStyles.boldLabel, GUILayout.ExpandWidth(true));
            if (string.IsNullOrWhiteSpace(_musicU))
            {
                if (GUILayout.Button("扫码登录", EditorStyles.miniButton, GUILayout.Width(64f)))
                {
                    _activeTab = 3;
                    StartQrLogin();
                }
            }
            else
            {
                if (GUILayout.Button("账号设置", EditorStyles.miniButton, GUILayout.Width(64f)))
                    _activeTab = 3;
            }
            EditorGUILayout.LabelField("v" + NCMVersion.Semver, EditorStyles.miniLabel, GUILayout.Width(44f));
            EditorGUILayout.EndHorizontal();

            int selectedCount = CountSelectedQueue();
            EditorGUILayout.LabelField(
                $"队列 {selectedCount}/{_queue.Count} 首 · 输出 {_settings.outputFolderAsset} · {FormatAccountSummary()}",
                EditorStyles.miniLabel);
            EditorGUILayout.EndVertical();
        }

        private void DrawFooterBar()
        {
            if (_isBusy)
            {
                EditorGUILayout.BeginHorizontal(EditorStyles.helpBox);
                Rect r = EditorGUILayout.GetControlRect(false, 20f);
                EditorGUI.ProgressBar(r, Mathf.Clamp01(_busyProgress), _busyLabel);
                if (GUILayout.Button("取消", GUILayout.Width(64f), GUILayout.Height(20f)))
                    _cts?.Cancel();
                EditorGUILayout.EndHorizontal();
            }

            EditorGUILayout.BeginHorizontal();
            using (new EditorGUI.DisabledScope(_isBusy || CountSelectedQueue() == 0))
            {
                if (GUILayout.Button("一键下载并生成曲包配置", GUILayout.Height(30f)))
                    StartBatchDownloadAndExport();
                if (GUILayout.Button("仅重新导出配置", GUILayout.Width(130f), GUILayout.Height(30f)))
                    RunExportOnly();
            }
            EditorGUILayout.EndHorizontal();
        }

        // -----------------------------------------------------------------
        // Tab 0: Fetch by URL / ID or Search
        // -----------------------------------------------------------------

        private void DrawFetchTab()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("1. 链接 / 分享文案 / ID 解析（单曲 · 歌单 · 专辑 · 歌手热门）", EditorStyles.boldLabel);
            EditorGUILayout.BeginHorizontal();
            _linkInput = EditorGUILayout.TextField("链接或 ID", _linkInput);
            _hintType = (NCMTargetType)EditorGUILayout.EnumPopup(_hintType, GUILayout.Width(96f));
            using (new EditorGUI.DisabledScope(_isBusy || string.IsNullOrWhiteSpace(_linkInput)))
            {
                if (GUILayout.Button("解析加入队列", GUILayout.Width(112f)))
                    StartResolveTarget(_linkInput, _hintType);
            }
            EditorGUILayout.EndHorizontal();
            EditorGUILayout.HelpBox("支持 music.163.com 链接、App 分享文本、163cn.tv 短链或纯数字 ID。", MessageType.None);
            EditorGUILayout.EndVertical();

            EditorGUILayout.Space(6f);

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("2. 在线搜索网易云曲库", EditorStyles.boldLabel);
            EditorGUILayout.BeginHorizontal();
            _searchKeyword = EditorGUILayout.TextField("关键词", _searchKeyword);
            _searchType = (NCMSearchType)EditorGUILayout.EnumPopup(_searchType, GUILayout.Width(96f));
            using (new EditorGUI.DisabledScope(_isBusy || string.IsNullOrWhiteSpace(_searchKeyword)))
            {
                if (GUILayout.Button("搜索", GUILayout.Width(72f)))
                    StartSearch(_searchKeyword, _searchType);
            }
            EditorGUILayout.EndHorizontal();

            if (_searchResults.Count > 0)
            {
                EditorGUILayout.Space(4f);
                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField($"搜索结果 ({_searchResults.Count})", EditorStyles.miniBoldLabel);
                if (_searchType == NCMSearchType.Song && GUILayout.Button("全部加入队列", GUILayout.Width(96f)))
                {
                    int added = 0;
                    var usedKeys = BuildUsedKeySet();
                    foreach (var item in _searchResults)
                    {
                        if (item.asTrack != null && AddTrackToQueue(CloneTrack(item.asTrack), usedKeys)) added++;
                    }
                    AddLog($"已加入 {added} 首搜索曲目到队列。");
                }
                EditorGUILayout.EndHorizontal();

                _searchScroll = EditorGUILayout.BeginScrollView(_searchScroll, GUILayout.Height(250f));
                for (int i = 0; i < _searchResults.Count; i++)
                {
                    var item = _searchResults[i];
                    EditorGUILayout.BeginHorizontal(EditorStyles.helpBox);
                    string feeTag = item.fee == 1 ? " [VIP]" : string.Empty;
                    string extra = item.type == NCMSearchType.Song
                        ? FormatMs(item.durationMs)
                        : $"{item.trackCount} 首";
                    EditorGUILayout.LabelField($"{item.name}{feeTag}", GUILayout.Width(210f));
                    EditorGUILayout.LabelField(item.subtitle, EditorStyles.miniLabel);
                    EditorGUILayout.LabelField(extra, EditorStyles.miniLabel, GUILayout.Width(52f));

                    using (new EditorGUI.DisabledScope(_isBusy))
                    {
                        if (item.type == NCMSearchType.Song)
                        {
                            if (GUILayout.Button("+ 队列", GUILayout.Width(64f)))
                            {
                                if (AddTrackToQueue(CloneTrack(item.asTrack)))
                                    AddLog("已加入队列: " + item.name);
                            }
                        }
                        else
                        {
                            if (GUILayout.Button("拉取全部", GUILayout.Width(72f)))
                            {
                                NCMTargetType targetType = item.type == NCMSearchType.Playlist
                                    ? NCMTargetType.Playlist
                                    : NCMTargetType.Album;
                                StartResolveTarget(item.id.ToString(), targetType);
                            }
                        }
                    }
                    EditorGUILayout.EndHorizontal();
                }
                EditorGUILayout.EndScrollView();
            }
            EditorGUILayout.EndVertical();
        }

        // -----------------------------------------------------------------
        // Tab 1: Queue & Export Settings
        // -----------------------------------------------------------------

        private void DrawQueueAndExportTab()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField($"待下载与封装队列 ({_queue.Count})", EditorStyles.boldLabel);
            if (GUILayout.Button("全选", GUILayout.Width(48f))) SetAllSelected(true);
            if (GUILayout.Button("反选", GUILayout.Width(48f))) InvertSelected();
            if (GUILayout.Button("去重", GUILayout.Width(48f))) DeduplicateQueue();
            if (GUILayout.Button(new GUIContent("统一标识", "将队列中所有歌曲的歌曲标识重新与歌曲名统一"), GUILayout.Width(68f)))
                SyncAllSongKeysToTitles();
            if (GUILayout.Button("清空", GUILayout.Width(48f)) &&
                (_queue.Count == 0 || EditorUtility.DisplayDialog("清空队列", "确定清空当前全部曲目？", "清空", "取消")))
            {
                _queue.Clear();
                _selectedQueueIndex = -1;
            }
            EditorGUILayout.EndHorizontal();

            _queueScroll = EditorGUILayout.BeginScrollView(_queueScroll, GUILayout.Height(195f));
            for (int i = 0; i < _queue.Count; i++)
            {
                var t = _queue[i];
                EditorGUILayout.BeginHorizontal(i == _selectedQueueIndex ? "SelectionRect" : EditorStyles.helpBox);
                t.selected = EditorGUILayout.Toggle(t.selected, GUILayout.Width(18f));
                if (GUILayout.Button($"{i + 1:D2}. {t.title} - {t.artist}", EditorStyles.label, GUILayout.ExpandWidth(true)))
                    _selectedQueueIndex = i;

                GUILayout.Label(t.DurationText, EditorStyles.miniLabel, GUILayout.Width(40f));
                GUILayout.Label(StateLabel(t), EditorStyles.miniLabel, GUILayout.Width(86f));

                using (new EditorGUI.DisabledScope(i == 0))
                {
                    if (GUILayout.Button("↑", GUILayout.Width(22f))) { SwapQueue(i, i - 1); _selectedQueueIndex = i - 1; }
                }
                using (new EditorGUI.DisabledScope(i >= _queue.Count - 1))
                {
                    if (GUILayout.Button("↓", GUILayout.Width(22f))) { SwapQueue(i, i + 1); _selectedQueueIndex = i + 1; }
                }
                if (GUILayout.Button("×", GUILayout.Width(22f)))
                {
                    _queue.RemoveAt(i);
                    _selectedQueueIndex = Mathf.Clamp(_selectedQueueIndex, -1, _queue.Count - 1);
                    EditorGUILayout.EndHorizontal();
                    break;
                }
                EditorGUILayout.EndHorizontal();
            }
            EditorGUILayout.EndScrollView();

            if (_selectedQueueIndex >= 0 && _selectedQueueIndex < _queue.Count)
            {
                var cur = _queue[_selectedQueueIndex];
                EditorGUILayout.Space(4f);
                EditorGUILayout.LabelField("选中曲目详情（导出时写入配置）", EditorStyles.miniBoldLabel);

                string prevTitle = cur.title;
                EditorGUI.BeginChangeCheck();
                cur.title = EditorGUILayout.TextField("歌曲名", cur.title);
                if (EditorGUI.EndChangeCheck())
                {
                    var otherKeys = BuildUsedKeySet(_selectedQueueIndex);
                    string oldAutoKey = NCMPaths.BuildSafeSongKey(
                        prevTitle, cur.songId, _selectedQueueIndex + 1,
                        new HashSet<string>(otherKeys, StringComparer.OrdinalIgnoreCase));
                    string oldSanitized = NCMPaths.SanitizeSongKey(prevTitle);
                    if (string.IsNullOrWhiteSpace(cur.songKey) ||
                        string.Equals(cur.songKey, oldAutoKey, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(cur.songKey, oldSanitized, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(cur.songKey, prevTitle, StringComparison.OrdinalIgnoreCase))
                    {
                        cur.songKey = NCMPaths.BuildSafeSongKey(cur.title, cur.songId, _selectedQueueIndex + 1, otherKeys);
                    }
                }

                EditorGUILayout.BeginHorizontal();
                cur.songKey = EditorGUILayout.TextField(
                    new GUIContent("歌曲标识", "默认与歌曲名保持统一（支持中/日/英等字符），将直接用于 VAMS 列表与菜单显示"),
                    cur.songKey);
                if (GUILayout.Button("同步歌名", GUILayout.Width(68f)))
                {
                    var otherKeys = BuildUsedKeySet(_selectedQueueIndex);
                    cur.songKey = NCMPaths.BuildSafeSongKey(cur.title, cur.songId, _selectedQueueIndex + 1, otherKeys);
                }
                EditorGUILayout.EndHorizontal();

                cur.artist = EditorGUILayout.TextField("歌手", cur.artist);
                if (!string.IsNullOrEmpty(cur.localAudioAssetPath))
                    EditorGUILayout.LabelField("本地音频", cur.localAudioAssetPath, EditorStyles.miniLabel);
                if (!string.IsNullOrEmpty(cur.localCoverAssetPath))
                    EditorGUILayout.LabelField("本地封面", cur.localCoverAssetPath, EditorStyles.miniLabel);
            }
            EditorGUILayout.EndVertical();

            EditorGUILayout.Space(6f);

            // Download & Pack configuration
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("下载目录与曲包封装", EditorStyles.boldLabel);

            EditorGUI.BeginChangeCheck();
            _settings.packName = EditorGUILayout.TextField("曲包名称", _settings.packName);
            if (EditorGUI.EndChangeCheck())
            {
                string slug = NCMPaths.SafePackSlug(_settings.packName, "MyMusicPack");
                _settings.outputFolderAsset = "Assets/Music/" + slug;
            }
            _settings.outputFolderAsset = DrawFolderField("保存目录 (Assets/...)", _settings.outputFolderAsset);

            _settings.quality = (NCMAudioQuality)EditorGUILayout.EnumPopup("目标音质", _settings.quality);
            _settings.fallbackLowerQuality = EditorGUILayout.Toggle("高音质受限时自动降级", _settings.fallbackLowerQuality);
            _settings.fallbackOuterMp3 = EditorGUILayout.Toggle("无链接时尝试外链 MP3", _settings.fallbackOuterMp3);

            EditorGUILayout.Space(4f);
            _settings.downloadAudio = EditorGUILayout.Toggle("下载音频文件", _settings.downloadAudio);
            _settings.downloadCover = EditorGUILayout.Toggle("下载专辑封面 (.jpg)", _settings.downloadCover);
            if (_settings.downloadCover)
            {
                EditorGUI.indentLevel++;
                _settings.coverSize = EditorGUILayout.IntPopup("封面尺寸", _settings.coverSize,
                    new[] { "512 x 512 (推荐)", "1024 x 1024", "原图尺寸" },
                    new[] { 512, 1024, 0 });
                _settings.optimizeCoverImport = EditorGUILayout.Toggle("优化封面导入 (关闭 Mipmap/压缩)", _settings.optimizeCoverImport);
                EditorGUI.indentLevel--;
            }

            _settings.downloadLyrics = EditorGUILayout.Toggle("下载 LRC 歌词", _settings.downloadLyrics);
            if (_settings.downloadLyrics)
            {
                EditorGUI.indentLevel++;
                _settings.downloadTranslatedLyrics = EditorGUILayout.Toggle("同时保存译文歌词 (.tr.lrc)", _settings.downloadTranslatedLyrics);
                EditorGUI.indentLevel--;
            }

            _settings.setDecompressOnLoad = EditorGUILayout.Toggle("音频自动设为 DecompressOnLoad", _settings.setDecompressOnLoad);
            _settings.overwriteExisting = EditorGUILayout.Toggle("覆盖已下载同名文件", _settings.overwriteExisting);
            EditorGUILayout.EndVertical();

            EditorGUILayout.Space(6f);

            // VAMS-compatible pack preset
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("播放器配置预设（生成标准 vams.bake/1 JSON）", EditorStyles.boldLabel);
            _settings.autoExportPackJson = EditorGUILayout.Toggle("下载后自动生成曲包配置", _settings.autoExportPackJson);

            bool hasVamsDir = Directory.Exists(NCMPaths.ToAbsolute("Assets/VAMS"));
            if (hasVamsDir)
                _settings.alsoWriteToVAMSConfigs = EditorGUILayout.Toggle("同时写入 Assets/VAMS/Configs", _settings.alsoWriteToVAMSConfigs);

            _settings.splitMaxSongsPerPack = EditorGUILayout.IntPopup("多曲目拆包策略", _settings.splitMaxSongsPerPack,
                new[] { "全部合并为一个曲包（配合分页推荐）", "每 8 首自动拆分为多包" },
                new[] { 0, 8 });

            DrawAssetPathField("歌词文字字体 (.ttf/.otf)", ref _settings.fontAssetPath, typeof(Font), "ttf,otf");
            DrawAssetPathField("数字/时间字体 (.ttf/.otf)", ref _settings.digitFontAssetPath, typeof(Font), "ttf,otf");
            if (GUILayout.Button("自动识别工程内中文字体", GUILayout.Height(22f)))
            {
                _settings.fontAssetPath = string.Empty;
                _settings.digitFontAssetPath = string.Empty;
                NCMPackExporter.AutoDetectProjectFonts(_settings);
            }

            _showAdvancedExport = EditorGUILayout.Foldout(_showAdvancedExport, "默认频谱与排版预设", true);
            if (_showAdvancedExport)
            {
                EditorGUI.indentLevel++;
                _settings.bilingualLayout = (NCMExportLayout)EditorGUILayout.EnumPopup("双语排版", _settings.bilingualLayout);
                _settings.spectrumStyle = (NCMExportSpectrumStyle)EditorGUILayout.EnumPopup("频谱样式", _settings.spectrumStyle);
                _settings.spectrumBands = EditorGUILayout.IntSlider("频段数", _settings.spectrumBands, 6, 48);
                _settings.maxCharsPerLine = EditorGUILayout.IntSlider("单行最大字数", _settings.maxCharsPerLine, 0, 32);
                _settings.tailSeconds = EditorGUILayout.FloatField("末行停留 (秒)", _settings.tailSeconds);
                _settings.keepEmptyLines = EditorGUILayout.Toggle("间奏保留音符行", _settings.keepEmptyLines);
                _settings.atlasCompress = EditorGUILayout.Toggle("字形图集压缩", _settings.atlasCompress);
                EditorGUI.indentLevel--;
            }

            if (_lastExportedConfigs.Count > 0)
            {
                EditorGUILayout.Space(4f);
                EditorGUILayout.HelpBox("已生成配置文件：\n" + string.Join("\n", _lastExportedConfigs), MessageType.Info);
                if (hasVamsDir && GUILayout.Button("打开 VAMS 播放器窗口进行烘焙", GUILayout.Height(24f)))
                    EditorApplication.ExecuteMenuItem("Tools/VAMS/Music Visualizer");
            }
            EditorGUILayout.EndVertical();
        }

        // -----------------------------------------------------------------
        // Tab 2: Local ID3 Unpacker & Optional ncm CLI
        // -----------------------------------------------------------------

        private void DrawLocalAndCliTab()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("本地音乐文件夹整理（自动解包 ID3 封面 + 配对 LRC）", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox(
                "如果你已经通过 codezjx/netease-cloud-music-dl (ncm) 或其他方式下载了自带封面的 MP3，可在此扫描目录：\n" +
                "• 自动读取 MP3 ID3v2 APIC 内嵌专辑封面并保存为 Covers/*.jpg\n" +
                "• 自动匹配同名 .lrc / .tr.lrc 歌词并填充歌单队列，一键生成完整配置 JSON",
                MessageType.Info);

            _localScanFolder = DrawFolderField("扫描目录", _localScanFolder);
            _extractId3Covers = EditorGUILayout.Toggle("解包 MP3 内嵌 ID3 封面", _extractId3Covers);
            _overwriteExtractedCovers = EditorGUILayout.Toggle("覆盖已有封面文件", _overwriteExtractedCovers);

            using (new EditorGUI.DisabledScope(_isBusy))
            {
                if (GUILayout.Button("扫描目录并导入到队列", GUILayout.Height(28f)))
                {
                    _logs.Clear();
                    var found = NCMLocalScanner.ScanFolder(_localScanFolder, _extractId3Covers, _overwriteExtractedCovers, _logs);
                    AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                    if (found.Count > 0)
                    {
                        _queue.Clear();
                        _queue.AddRange(found);
                        _selectedQueueIndex = 0;
                        _settings.outputFolderAsset = _localScanFolder;
                        string folderName = Path.GetFileName(_localScanFolder.TrimEnd('/'));
                        if (!string.IsNullOrEmpty(folderName) && !folderName.Equals("Music", StringComparison.OrdinalIgnoreCase))
                            _settings.packName = NCMPaths.SafePackSlug(folderName, _settings.packName);
                        _activeTab = 1;
                    }
                }
            }
            EditorGUILayout.EndVertical();

            EditorGUILayout.Space(6f);

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("外部 codezjx/netease-cloud-music-dl (ncm CLI) 联动（可选）", EditorStyles.boldLabel);
            _settings.externalNcmExecutable = EditorGUILayout.TextField("ncm 命令路径", _settings.externalNcmExecutable);
            using (new EditorGUI.DisabledScope(_isBusy || string.IsNullOrWhiteSpace(_linkInput)))
            {
                if (GUILayout.Button("使用本机 ncm 下载上方链接后自动扫描整理", GUILayout.Height(26f)))
                    StartExternalNcmCliAndScan();
            }
            EditorGUILayout.EndVertical();
        }

        // -----------------------------------------------------------------
        // Tab 3: Cookie & Logs
        // -----------------------------------------------------------------

        private void DrawSettingsAndLogsTab()
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("网易云账号登录（扫码自动获取 Cookie，仅本机 EditorPrefs 私有保存）", EditorStyles.boldLabel);

            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField("当前状态：" + FormatAccountSummary(), EditorStyles.miniBoldLabel);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button(_qrActive ? "刷新二维码" : "扫码登录", GUILayout.Width(84f)))
                StartQrLogin();
            if (!string.IsNullOrWhiteSpace(_musicU))
            {
                if (GUILayout.Button("验证状态", GUILayout.Width(68f)))
                    StartVerifyAccount();
                if (GUILayout.Button("退出登录", GUILayout.Width(68f)))
                    LogoutAccount();
            }
            EditorGUILayout.EndHorizontal();

            if (_qrActive || !string.IsNullOrEmpty(_qrStatusText))
            {
                EditorGUILayout.Space(6f);
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                EditorGUILayout.BeginHorizontal();
                if (_qrTexture != null)
                {
                    Rect qrRect = GUILayoutUtility.GetRect(172f, 172f, GUILayout.Width(172f), GUILayout.Height(172f));
                    EditorGUI.DrawPreviewTexture(qrRect, _qrTexture, null, ScaleMode.ScaleToFit);
                    GUILayout.Space(10f);
                }

                EditorGUILayout.BeginVertical();
                EditorGUILayout.LabelField("手机网易云音乐 App 扫码登录", EditorStyles.boldLabel);
                EditorGUILayout.Space(4f);
                EditorGUILayout.LabelField(_qrStatusText, EditorStyles.wordWrappedLabel);
                EditorGUILayout.Space(6f);
                EditorGUILayout.BeginHorizontal();
                if (_qrExpired && GUILayout.Button("重新获取二维码", GUILayout.Width(112f)))
                    StartQrLogin();
                if (_qrActive && GUILayout.Button("取消扫码", GUILayout.Width(76f)))
                    CancelQrLogin(clearStatus: true);
                EditorGUILayout.EndHorizontal();
                EditorGUILayout.EndVertical();

                EditorGUILayout.EndHorizontal();
                EditorGUILayout.EndVertical();
            }

            EditorGUILayout.Space(4f);
            _showManualCookie = EditorGUILayout.Foldout(_showManualCookie, "高级：手动填写 / 查看 MUSIC_U Cookie", true);
            if (_showManualCookie)
            {
                EditorGUI.indentLevel++;
                _showCookieField = EditorGUILayout.Toggle("显示明文 Cookie", _showCookieField);
                EditorGUI.BeginChangeCheck();
                _musicU = _showCookieField
                    ? EditorGUILayout.TextField("MUSIC_U", _musicU)
                    : EditorGUILayout.PasswordField("MUSIC_U", _musicU);
                if (EditorGUI.EndChangeCheck())
                {
                    _accountNickname = string.Empty;
                    _accountVipType = 0;
                    SavePrefs();
                }
                EditorGUI.indentLevel--;
            }

            EditorGUILayout.HelpBox("扫码登录成功后会自动保存 MUSIC_U 到本机 EditorPrefs，用于获取个人账号已购/VIP 音质；凭证不会写入工程文件或导出的 JSON 配置中。", MessageType.None);
            EditorGUILayout.EndVertical();

            EditorGUILayout.Space(6f);

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.BeginHorizontal();
            EditorGUILayout.LabelField($"执行日志 ({_logs.Count})", EditorStyles.boldLabel);
            if (GUILayout.Button("清空日志", GUILayout.Width(72f))) _logs.Clear();
            EditorGUILayout.EndHorizontal();

            _logScroll = EditorGUILayout.BeginScrollView(_logScroll, GUILayout.Height(260f));
            foreach (string line in _logs)
                EditorGUILayout.LabelField(line, EditorStyles.wordWrappedMiniLabel);
            EditorGUILayout.EndScrollView();
            EditorGUILayout.EndVertical();
        }

        // -----------------------------------------------------------------
        // Async Actions
        // -----------------------------------------------------------------

        private void StartQrLogin()
        {
            CancelQrLogin(clearStatus: false);
            _qrCts = new CancellationTokenSource();
            var ct = _qrCts.Token;

            _qrActive = true;
            _qrExpired = false;
            _qrStatusText = "正在向网易云请求登录二维码...";
            Repaint();

            Task.Run(async () =>
            {
                try
                {
                    using (var api = new NCMApiClient(string.Empty))
                    {
                        var qrInfo = await api.CreateQrLoginKeyAsync(ct);
                        bool[,] matrix = NCMQrCode.Encode(qrInfo.qrUrl);

                        EnqueueMainThread(() =>
                        {
                            if (ct.IsCancellationRequested) return;
                            DestroyQrTexture();
                            _qrTexture = NCMQrCode.CreateTexture(matrix, 6, 4);
                            _qrStatusText = "请打开手机「网易云音乐」App 扫描左侧二维码登录...";
                            AddLog("已生成扫码登录二维码，等待手机扫码。");
                        });

                        while (!ct.IsCancellationRequested)
                        {
                            await Task.Delay(2000, ct);
                            var poll = await api.PollQrLoginAsync(qrInfo.unikey, qrInfo.qrType, ct);

                            if (poll.code == 801)
                            {
                                continue;
                            }
                            if (poll.code == 802)
                            {
                                string nick = poll.nickname;
                                EnqueueMainThread(() =>
                                {
                                    if (ct.IsCancellationRequested) return;
                                    _qrStatusText = string.IsNullOrEmpty(nick)
                                        ? "已扫码，请在手机上点击「确认登录」..."
                                        : $"已扫码（{nick}），请在手机上点击「确认登录」...";
                                });
                                continue;
                            }
                            if (poll.code == 800)
                            {
                                EnqueueMainThread(() =>
                                {
                                    if (ct.IsCancellationRequested) return;
                                    _qrActive = false;
                                    _qrExpired = true;
                                    _qrStatusText = "二维码已过期，请点击「重新获取二维码」。";
                                    AddLog("扫码登录二维码已过期。");
                                });
                                return;
                            }
                            if (poll.code == 803)
                            {
                                if (string.IsNullOrEmpty(poll.musicU))
                                {
                                    EnqueueMainThread(() =>
                                    {
                                        if (ct.IsCancellationRequested) return;
                                        _qrActive = false;
                                        _qrExpired = true;
                                        _qrStatusText = "授权已确认，但响应头中未返回 MUSIC_U，请重试或改用手动填写 Cookie。";
                                        AddLog("扫码登录返回 803，但未提取到 MUSIC_U。");
                                    });
                                    return;
                                }

                                api.SetCookie(poll.musicU);
                                NCMAccountProfile profile = null;
                                try { profile = await api.FetchAccountProfileAsync(ct); }
                                catch (Exception) { }

                                EnqueueMainThread(() =>
                                {
                                    if (ct.IsCancellationRequested) return;
                                    _musicU = poll.musicU;
                                    if (profile != null && profile.isLoggedIn)
                                    {
                                        _accountNickname = profile.nickname;
                                        _accountVipType = profile.vipType;
                                    }
                                    else if (!string.IsNullOrEmpty(poll.nickname))
                                    {
                                        _accountNickname = poll.nickname;
                                        _accountVipType = 0;
                                    }
                                    SavePrefs();
                                    CancelQrLogin(clearStatus: false);
                                    _qrStatusText = $"登录成功！当前账号：{FormatAccountSummary()}";
                                    AddLog("扫码登录成功，已自动保存 MUSIC_U：" + FormatAccountSummary());
                                });
                                return;
                            }

                            // Unexpected status (e.g. risk control -462 / 8821)
                            string errMsg = string.IsNullOrEmpty(poll.message)
                                ? $"状态码 {poll.code}"
                                : $"code={poll.code}: {poll.message}";
                            EnqueueMainThread(() =>
                            {
                                if (ct.IsCancellationRequested) return;
                                _qrActive = false;
                                _qrExpired = true;
                                _qrStatusText = $"扫码登录中断（{errMsg}）。可重试刷新二维码，或在下方展开手动填写 MUSIC_U。";
                                AddLog("扫码登录中断：" + errMsg);
                            });
                            return;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // Cancelled cleanly by user or window close.
                }
                catch (Exception ex)
                {
                    EnqueueMainThread(() =>
                    {
                        _qrActive = false;
                        _qrExpired = true;
                        _qrStatusText = "扫码登录失败：" + ex.Message;
                        AddLog("扫码登录异常：" + ex.Message);
                    });
                }
            });
        }

        private void StartVerifyAccount()
        {
            if (string.IsNullOrWhiteSpace(_musicU)) return;
            string cookieCopy = _musicU;
            AddLog("正在验证当前 Cookie 登录状态...");

            Task.Run(async () =>
            {
                try
                {
                    using (var api = new NCMApiClient(cookieCopy))
                    {
                        var profile = await api.FetchAccountProfileAsync(CancellationToken.None);
                        EnqueueMainThread(() =>
                        {
                            if (profile.isLoggedIn)
                            {
                                _accountNickname = profile.nickname;
                                _accountVipType = profile.vipType;
                                SavePrefs();
                                AddLog("账号状态有效：" + FormatAccountSummary());
                            }
                            else
                            {
                                _accountNickname = string.Empty;
                                _accountVipType = 0;
                                SavePrefs();
                                AddLog("当前 Cookie 可能已过期或无效，建议重新扫码登录。");
                            }
                        });
                    }
                }
                catch (Exception ex)
                {
                    EnqueueMainThread(() => AddLog("验证账号状态失败：" + ex.Message));
                }
            });
        }

        private void LogoutAccount()
        {
            CancelQrLogin(clearStatus: true);
            _musicU = string.Empty;
            _accountNickname = string.Empty;
            _accountVipType = 0;
            SavePrefs();
            AddLog("已退出网易云账号并清空本机保存的 Cookie。");
            Repaint();
        }

        private void CancelQrLogin(bool clearStatus)
        {
            if (_qrCts != null)
            {
                try { _qrCts.Cancel(); } catch (Exception) { }
                _qrCts.Dispose();
                _qrCts = null;
            }
            _qrActive = false;
            _qrExpired = false;
            DestroyQrTexture();
            if (clearStatus) _qrStatusText = string.Empty;
        }

        private void DestroyQrTexture()
        {
            if (_qrTexture != null)
            {
                UnityEngine.Object.DestroyImmediate(_qrTexture);
                _qrTexture = null;
            }
        }

        private string FormatAccountSummary()
        {
            if (string.IsNullOrWhiteSpace(_musicU))
                return "匿名模式";
            if (!string.IsNullOrEmpty(_accountNickname))
                return _accountVipType > 0 ? $"已登录：{_accountNickname} [VIP]" : $"已登录：{_accountNickname}";
            return "已配置 Cookie";
        }

        private void StartResolveTarget(string rawInput, NCMTargetType hint)
        {
            if (_isBusy) return;
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            string cookieCopy = _musicU;

            SetBusy(true, "正在解析网易云链接/歌单...", 0.15f);
            Task.Run(async () =>
            {
                try
                {
                    using (var api = new NCMApiClient(cookieCopy))
                    {
                        var resolved = await api.ResolveInputAsync(rawInput, hint, ct);
                        EnqueueMainThread(() =>
                        {
                            int added = 0;
                            var usedKeys = BuildUsedKeySet();
                            foreach (var t in resolved.tracks)
                            {
                                if (AddTrackToQueue(t, usedKeys)) added++;
                            }
                            if ((resolved.type == NCMTargetType.Playlist || resolved.type == NCMTargetType.Album) &&
                                !string.IsNullOrEmpty(resolved.label))
                            {
                                string slug = NCMPaths.SafePackSlug(resolved.label, "MusicPack");
                                _settings.packName = slug;
                                _settings.outputFolderAsset = "Assets/Music/" + slug;
                            }
                            AddLog($"解析完成 [{resolved.label}]：新增 {added} 首（共获取 {resolved.tracks.Count} 首）。");
                            SetBusy(false, string.Empty, 0f);
                            _activeTab = 1;
                        });
                    }
                }
                catch (OperationCanceledException)
                {
                    EnqueueMainThread(() => { AddLog("已取消解析。"); SetBusy(false, string.Empty, 0f); });
                }
                catch (Exception ex)
                {
                    EnqueueMainThread(() =>
                    {
                        AddLog("解析失败: " + ex.Message);
                        EditorUtility.DisplayDialog("解析失败", ex.Message, "确定");
                        SetBusy(false, string.Empty, 0f);
                    });
                }
            });
        }

        private void StartSearch(string keyword, NCMSearchType type)
        {
            if (_isBusy) return;
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            string cookieCopy = _musicU;

            SetBusy(true, "正在搜索网易云曲库...", 0.3f);
            Task.Run(async () =>
            {
                try
                {
                    using (var api = new NCMApiClient(cookieCopy))
                    {
                        var items = await api.SearchAsync(keyword, type, 30, ct);
                        EnqueueMainThread(() =>
                        {
                            _searchResults.Clear();
                            _searchResults.AddRange(items);
                            AddLog($"搜索 \"{keyword}\" 返回 {items.Count} 条结果。");
                            SetBusy(false, string.Empty, 0f);
                        });
                    }
                }
                catch (Exception ex)
                {
                    EnqueueMainThread(() =>
                    {
                        AddLog("搜索失败: " + ex.Message);
                        SetBusy(false, string.Empty, 0f);
                    });
                }
            });
        }

        private void StartBatchDownloadAndExport()
        {
            if (_isBusy) return;
            SavePrefs();
            _lastExportedConfigs.Clear();

            var jobs = new List<NCMTrackEntry>();
            var usedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _queue.Count; i++)
            {
                var t = _queue[i];
                if (!t.selected) continue;
                t.songKey = NCMPaths.BuildSafeSongKey(t.songKey, t.title, t.songId, i + 1, usedKeys);
                jobs.Add(t);
            }
            if (jobs.Count == 0) return;

            string baseFolderAsset = NCMPaths.EnsureAssetFolder(_settings.outputFolderAsset);
            string baseFolderAbs = NCMPaths.ToAbsolute(baseFolderAsset);
            string coversAbs = Path.Combine(baseFolderAbs, "Covers");
            string lyricsAbs = Path.Combine(baseFolderAbs, "Lyrics");
            Directory.CreateDirectory(baseFolderAbs);
            if (_settings.downloadCover) Directory.CreateDirectory(coversAbs);
            if (_settings.downloadLyrics) Directory.CreateDirectory(lyricsAbs);

            string cookieCopy = _musicU;
            var settingsSnap = JsonUtility.FromJson<NCMDownloadSettings>(JsonUtility.ToJson(_settings));

            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;

            SetBusy(true, "准备开始下载...", 0f);
            AddLog($"开始批量下载 {jobs.Count} 首曲目到 {baseFolderAsset}");

            Task.Run(async () =>
            {
                int doneCount = 0;
                int trialCount = 0;
                int failCount = 0;

                try
                {
                    using (var api = new NCMApiClient(cookieCopy))
                    {
                        for (int idx = 0; idx < jobs.Count; idx++)
                        {
                            ct.ThrowIfCancellationRequested();
                            var job = jobs[idx];
                            float baseProg = idx / (float)jobs.Count;
                            UpdateBusyProgress($"({idx + 1}/{jobs.Count}) {job.title}", baseProg);

                            string artistFirst = string.IsNullOrEmpty(job.artist) ? "Unknown" : job.artist;
                            string fileStem = $"{idx + 1:D2}_{NCMPaths.SanitizeFileName(job.title)} - {NCMPaths.SanitizeFileName(artistFirst)}";
                            string mediaStem = $"{idx + 1:D2}_{NCMPaths.SanitizeFileName(job.title)}";

                            try
                            {
                                bool hadTrial = false;

                                if (settingsSnap.downloadAudio && job.songId > 0)
                                {
                                    var urlInfo = await api.ResolveDownloadUrlAsync(
                                        job.songId,
                                        settingsSnap.quality,
                                        settingsSnap.fallbackLowerQuality,
                                        settingsSnap.fallbackOuterMp3,
                                        ct);

                                    if (string.IsNullOrEmpty(urlInfo.url))
                                        throw new InvalidOperationException("未获取到可用音频地址（可能需要 VIP Cookie 或版权下架）");

                                    string ext = string.IsNullOrEmpty(urlInfo.ext) ? "mp3" : urlInfo.ext.TrimStart('.');
                                    string audioAbs = Path.Combine(baseFolderAbs, fileStem + "." + ext);

                                    if (settingsSnap.overwriteExisting || !File.Exists(audioAbs))
                                        await api.DownloadBinaryAsync(urlInfo.url, audioAbs, ct);

                                    job.localAudioAssetPath = NCMPaths.ToAssetPath(audioAbs).Replace('\\', '/');
                                    hadTrial = urlInfo.isTrial;
                                }

                                if (settingsSnap.downloadCover && !string.IsNullOrEmpty(job.coverUrl))
                                {
                                    string coverUrl = settingsSnap.coverSize > 0
                                        ? $"{job.coverUrl}?param={settingsSnap.coverSize}y{settingsSnap.coverSize}"
                                        : job.coverUrl;
                                    string coverAbs = Path.Combine(coversAbs, mediaStem + ".jpg");
                                    if (settingsSnap.overwriteExisting || !File.Exists(coverAbs))
                                        await api.DownloadBinaryAsync(coverUrl, coverAbs, ct);
                                    job.localCoverAssetPath = NCMPaths.ToAssetPath(coverAbs).Replace('\\', '/');
                                }

                                if (settingsSnap.downloadLyrics && job.songId > 0)
                                {
                                    var lrc = await api.FetchLyricsAsync(job.songId, ct);
                                    if (!lrc.noLyric && !string.IsNullOrWhiteSpace(lrc.primaryLrc))
                                    {
                                        string priAbs = Path.Combine(lyricsAbs, mediaStem + ".lrc");
                                        string formatted = NCMId3Extractor.FormatLrcWithMetadata(
                                            lrc.primaryLrc, job.title, job.artist, job.album);
                                        if (settingsSnap.overwriteExisting || !File.Exists(priAbs))
                                            File.WriteAllText(priAbs, formatted, new UTF8Encoding(false));
                                        job.localLrcPrimaryAssetPath = NCMPaths.ToAssetPath(priAbs).Replace('\\', '/');

                                        if (settingsSnap.downloadTranslatedLyrics && !string.IsNullOrWhiteSpace(lrc.translatedLrc))
                                        {
                                            string trAbs = Path.Combine(lyricsAbs, mediaStem + ".tr.lrc");
                                            if (settingsSnap.overwriteExisting || !File.Exists(trAbs))
                                                File.WriteAllText(trAbs, lrc.translatedLrc, new UTF8Encoding(false));
                                            job.localLrcSecondaryAssetPath = NCMPaths.ToAssetPath(trAbs).Replace('\\', '/');
                                        }
                                    }
                                }

                                job.state = hadTrial ? NCMDownloadState.TrialOnly : NCMDownloadState.Done;
                                job.statusNote = hadTrial ? "试听片段" : "完成";
                                if (hadTrial) trialCount++;
                                else doneCount++;
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (Exception songEx)
                            {
                                job.state = NCMDownloadState.Failed;
                                job.statusNote = "失败";
                                failCount++;
                                EnqueueMainThread(() => AddLog($"[失败] {job.title}: {songEx.Message}"));
                            }
                        }

                        EnqueueMainThread(() =>
                        {
                            AddLog($"下载结束：成功 {doneCount} 首，试听片段 {trialCount} 首，失败 {failCount} 首。");
                            if (settingsSnap.autoExportPackJson)
                                RunExportOnly();
                            else
                                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                            SetBusy(false, string.Empty, 0f);
                        });
                    }
                }
                catch (OperationCanceledException)
                {
                    EnqueueMainThread(() =>
                    {
                        AddLog("用户已取消下载任务。");
                        AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                        SetBusy(false, string.Empty, 0f);
                    });
                }
                catch (Exception fatal)
                {
                    EnqueueMainThread(() =>
                    {
                        AddLog("下载异常终止: " + fatal.Message);
                        SetBusy(false, string.Empty, 0f);
                    });
                }
            });
        }

        private void StartExternalNcmCliAndScan()
        {
            if (_isBusy) return;
            string raw = _linkInput.Trim();
            if (!NCMApiClient.TryExtractTypeAndId(raw, _hintType, out NCMTargetType ttype, out long id))
            {
                EditorUtility.DisplayDialog("无法识别", "请输入有效的网易云链接或 ID。", "确定");
                return;
            }

            string mode = "-s";
            if (ttype == NCMTargetType.Playlist) mode = "-p";
            else if (ttype == NCMTargetType.Album) mode = "-a";

            string folderAsset = NCMPaths.EnsureAssetFolder(_settings.outputFolderAsset);
            string folderAbs = NCMPaths.ToAbsolute(folderAsset);
            string exe = _settings.externalNcmExecutable;

            SetBusy(true, "正在运行外部 ncm CLI...", 0.35f);
            Task.Run(() =>
            {
                try
                {
                    int code = NCMLocalScanner.RunExternalNcmCli(exe, mode, id.ToString(), folderAbs, out string cliOut);
                    EnqueueMainThread(() =>
                    {
                        AddLog($"ncm CLI 退出码={code}\n{cliOut}");
                        var scanned = NCMLocalScanner.ScanFolder(folderAsset, true, _overwriteExtractedCovers, _logs);
                        AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                        if (scanned.Count > 0)
                        {
                            _queue.Clear();
                            _queue.AddRange(scanned);
                            RunExportOnly();
                            _activeTab = 1;
                        }
                        SetBusy(false, string.Empty, 0f);
                    });
                }
                catch (Exception ex)
                {
                    EnqueueMainThread(() =>
                    {
                        AddLog("调用外部 ncm 失败: " + ex.Message);
                        SetBusy(false, string.Empty, 0f);
                    });
                }
            });
        }

        private void RunExportOnly()
        {
            _lastExportedConfigs.Clear();
            var exported = NCMPackExporter.ExportPacks(_queue, _settings, _logs);
            _lastExportedConfigs.AddRange(exported);
            if (exported.Count == 0)
                EditorUtility.DisplayDialog("无可导出曲目", "请先下载音频或扫描本地音频文件夹。", "确定");
        }

        // -----------------------------------------------------------------
        // UI & Queue Helpers
        // -----------------------------------------------------------------

        private static string DrawFolderField(string label, string assetPath)
        {
            string norm = (assetPath ?? string.Empty).Replace('\\', '/').TrimEnd('/');
            var cur = AssetDatabase.IsValidFolder(norm) ? AssetDatabase.LoadAssetAtPath<DefaultAsset>(norm) : null;
            EditorGUILayout.BeginHorizontal();
            string typed = EditorGUILayout.TextField(label, norm);
            var picked = EditorGUILayout.ObjectField(cur, typeof(DefaultAsset), false, GUILayout.Width(130f));
            EditorGUILayout.EndHorizontal();

            if (picked != cur && picked != null)
            {
                string ap = AssetDatabase.GetAssetPath(picked);
                if (AssetDatabase.IsValidFolder(ap)) return ap;
            }
            return typed;
        }

        private static void DrawAssetPathField(string label, ref string path, Type objType, string exts)
        {
            EditorGUILayout.BeginHorizontal();
            UnityEngine.Object cur = !string.IsNullOrEmpty(path) && path.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase)
                ? AssetDatabase.LoadAssetAtPath(path, objType)
                : null;
            var picked = EditorGUILayout.ObjectField(label, cur, objType, false);
            if (picked != cur)
                path = picked == null ? string.Empty : AssetDatabase.GetAssetPath(picked);
            if (GUILayout.Button("浏览", GUILayout.Width(46f)))
            {
                string startDir = !string.IsNullOrEmpty(path)
                    ? Path.GetDirectoryName(NCMPaths.ToAbsolute(path))
                    : Application.dataPath;
                string file = EditorUtility.OpenFilePanel(label, startDir, exts);
                if (!string.IsNullOrEmpty(file)) path = NCMPaths.ToAssetPath(file);
            }
            EditorGUILayout.EndHorizontal();
        }

        private bool AddTrackToQueue(NCMTrackEntry entry, HashSet<string> usedKeys = null)
        {
            if (entry == null) return false;
            if (entry.songId > 0)
            {
                foreach (var existing in _queue)
                {
                    if (existing.songId == entry.songId) return false;
                }
            }
            var keys = usedKeys ?? BuildUsedKeySet();
            entry.songKey = NCMPaths.BuildSafeSongKey(entry.songKey, entry.title, entry.songId, _queue.Count + 1, keys);
            _queue.Add(entry);
            return true;
        }

        private HashSet<string> BuildUsedKeySet(int excludeIndex = -1)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _queue.Count; i++)
            {
                if (i == excludeIndex) continue;
                var t = _queue[i];
                if (!string.IsNullOrEmpty(t.songKey)) set.Add(t.songKey);
            }
            return set;
        }

        private void SyncAllSongKeysToTitles()
        {
            if (_queue.Count == 0) return;
            var usedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < _queue.Count; i++)
            {
                var t = _queue[i];
                t.songKey = NCMPaths.BuildSafeSongKey(t.title, t.songId, i + 1, usedKeys);
            }
            AddLog($"已将全部 {_queue.Count} 首曲目的歌曲标识与歌曲名统一。");
        }

        private static NCMTrackEntry CloneTrack(NCMTrackEntry src) => new NCMTrackEntry
        {
            selected = src.selected,
            songId = src.songId,
            songKey = src.songKey,
            title = src.title,
            artist = src.artist,
            album = src.album,
            durationMs = src.durationMs,
            coverUrl = src.coverUrl,
            fee = src.fee,
        };

        private void SwapQueue(int a, int b)
        {
            var tmp = _queue[a];
            _queue[a] = _queue[b];
            _queue[b] = tmp;
        }

        private void SetAllSelected(bool val)
        {
            foreach (var t in _queue) t.selected = val;
        }

        private void InvertSelected()
        {
            foreach (var t in _queue) t.selected = !t.selected;
        }

        private void DeduplicateQueue()
        {
            var seenIds = new HashSet<long>();
            for (int i = _queue.Count - 1; i >= 0; i--)
            {
                long id = _queue[i].songId;
                if (id > 0 && !seenIds.Add(id))
                    _queue.RemoveAt(i);
            }
        }

        private int CountSelectedQueue()
        {
            int c = 0;
            foreach (var t in _queue) if (t.selected) c++;
            return c;
        }

        private static string StateLabel(NCMTrackEntry t)
        {
            if (!string.IsNullOrEmpty(t.statusNote)) return t.statusNote;
            switch (t.state)
            {
                case NCMDownloadState.Done:      return "已完成";
                case NCMDownloadState.TrialOnly: return "试听片段";
                case NCMDownloadState.Failed:    return "失败";
                case NCMDownloadState.Skipped:   return "已跳过";
                default:                         return t.fee == 1 ? "待下载[VIP]" : "待下载";
            }
        }

        private static string FormatMs(int ms)
        {
            int s = Mathf.Max(0, ms / 1000);
            return $"{s / 60}:{s % 60:D2}";
        }

        private void SetBusy(bool busy, string label, float progress)
        {
            _isBusy = busy;
            _busyLabel = label;
            _busyProgress = progress;
            Repaint();
        }

        private void UpdateBusyProgress(string label, float progress)
        {
            EnqueueMainThread(() =>
            {
                _busyLabel = label;
                _busyProgress = progress;
            });
        }

        private void EnqueueMainThread(Action action)
        {
            lock (_asyncLock)
                _mainThreadActions.Enqueue(action);
        }

        private void AddLog(string msg)
        {
            string line = $"[{DateTime.Now:HH:mm:ss}] {msg}";
            _logs.Add(line);
            if (_logs.Count > 300) _logs.RemoveAt(0);
        }

        private void SavePrefs()
        {
            EditorPrefs.SetString(PrefsSettingsKey, JsonUtility.ToJson(_settings));
            EditorPrefs.SetString(PrefsCookieKey, _musicU ?? string.Empty);
            EditorPrefs.SetString(PrefsAccountNickKey, _accountNickname ?? string.Empty);
            EditorPrefs.SetInt(PrefsAccountVipKey, _accountVipType);
        }

        private void LoadPrefs()
        {
            string raw = EditorPrefs.GetString(PrefsSettingsKey, string.Empty);
            if (!string.IsNullOrEmpty(raw))
            {
                var loaded = JsonUtility.FromJson<NCMDownloadSettings>(raw);
                if (loaded != null) _settings = loaded;
            }
            _musicU = EditorPrefs.GetString(PrefsCookieKey, string.Empty);
            _accountNickname = EditorPrefs.GetString(PrefsAccountNickKey, string.Empty);
            _accountVipType = EditorPrefs.GetInt(PrefsAccountVipKey, 0);
        }
    }
}

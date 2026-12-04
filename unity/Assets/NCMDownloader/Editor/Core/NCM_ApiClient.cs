using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace NCMDownloader
{
    public sealed class NCMResolvedTarget
    {
        public NCMTargetType type;
        public long id;
        public string label = string.Empty;
        public List<NCMTrackEntry> tracks = new List<NCMTrackEntry>();
    }

    public sealed class NCMSearchResultItem
    {
        public NCMSearchType type;
        public long id;
        public string name = string.Empty;
        public string subtitle = string.Empty;
        public int trackCount;
        public int durationMs;
        public int fee;
        public NCMTrackEntry asTrack;
    }

    public sealed class NCMLyricPayload
    {
        public string primaryLrc = string.Empty;
        public string translatedLrc = string.Empty;
        public bool noLyric;
    }

    public sealed class NCMAudioUrlResult
    {
        public string url = string.Empty;
        public string ext = "mp3";
        public bool isTrial;
        public long bitrate;
    }

    public sealed class NCMQrKeyResult
    {
        public string unikey = string.Empty;
        public string qrUrl = string.Empty;
        public int qrType = 3;
    }

    public sealed class NCMQrPollResult
    {
        public int code; // 800=expired, 801=waiting, 802=confirming, 803=success
        public string message = string.Empty;
        public string nickname = string.Empty;
        public string musicU = string.Empty;
        public string csrf = string.Empty;
    }

    public sealed class NCMAccountProfile
    {
        public bool isLoggedIn;
        public long userId;
        public string nickname = string.Empty;
        public int vipType;
    }

    public sealed class NCMApiClient : IDisposable
    {
        private const string BaseUrl = "https://music.163.com";
        private const string DefaultUserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 " +
            "(KHTML, like Gecko) Chrome/124.0.0.0 Safari/537.36";

        private readonly HttpClient _http;
        private string _musicU = string.Empty;

        public NCMApiClient(string musicU = "")
        {
            _musicU = SanitizeCookieValue(musicU);
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                UseCookies = false,
            };
            _http = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(30),
            };
        }

        public void SetCookie(string musicU)
        {
            _musicU = SanitizeCookieValue(musicU);
        }

        public void Dispose()
        {
            _http?.Dispose();
        }

        // -----------------------------------------------------------------
        // URL / Share-Text Resolution
        // -----------------------------------------------------------------

        public async Task<NCMResolvedTarget> ResolveInputAsync(
            string rawInput,
            NCMTargetType hintType,
            CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(rawInput))
                throw new ArgumentException("请输入歌曲/歌单/专辑/歌手链接或 ID。");

            string text = rawInput.Trim();

            // Expand short links such as http://163cn.tv/xxxx
            var shortMatch = Regex.Match(text, @"https?://(?:163cn\.tv|y\.music\.163\.com)/\S+", RegexOptions.IgnoreCase);
            if (shortMatch.Success)
            {
                string expanded = await ResolveRedirectUrlAsync(shortMatch.Value, ct);
                if (!string.IsNullOrEmpty(expanded))
                    text = expanded + " " + text;
            }

            if (!TryExtractTypeAndId(text, hintType, out NCMTargetType detectedType, out long id))
                throw new InvalidOperationException("未能从输入中识别出网易云歌曲、歌单、专辑或歌手 ID。");

            switch (detectedType)
            {
                case NCMTargetType.Playlist:
                    return await FetchPlaylistAsync(id, ct);
                case NCMTargetType.Album:
                    return await FetchAlbumAsync(id, ct);
                case NCMTargetType.Artist:
                    return await FetchArtistHotAsync(id, ct);
                case NCMTargetType.Song:
                default:
                    var songs = await FetchSongsByIdsAsync(new[] { id }, ct);
                    if (songs.Count == 0)
                        throw new InvalidOperationException("未找到歌曲 ID: " + id);
                    return new NCMResolvedTarget
                    {
                        type = NCMTargetType.Song,
                        id = id,
                        label = songs[0].title,
                        tracks = songs,
                    };
            }
        }

        public static bool TryExtractTypeAndId(string input, NCMTargetType hintType, out NCMTargetType type, out long id)
        {
            type = NCMTargetType.Song;
            id = 0;
            if (string.IsNullOrWhiteSpace(input)) return false;

            string trimmed = input.Trim();
            if (Regex.IsMatch(trimmed, @"^\d{4,15}$") && long.TryParse(trimmed, out long pureId))
            {
                type = hintType == NCMTargetType.Auto ? NCMTargetType.Song : hintType;
                id = pureId;
                return true;
            }

            var pathId = Regex.Match(trimmed, @"/(playlist|album|artist|song)\b[^\d]{0,24}(?:id=)?(\d{4,15})", RegexOptions.IgnoreCase);
            if (pathId.Success && long.TryParse(pathId.Groups[2].Value, out id))
            {
                type = ParseKindToken(pathId.Groups[1].Value);
                return true;
            }

            var kindQuery = Regex.Match(trimmed, @"\b(playlist|album|artist|song)\b.*?\bid=(\d{4,15})", RegexOptions.IgnoreCase);
            if (kindQuery.Success && long.TryParse(kindQuery.Groups[2].Value, out id))
            {
                type = ParseKindToken(kindQuery.Groups[1].Value);
                return true;
            }

            var idOnly = Regex.Match(trimmed, @"\bid=(\d{4,15})", RegexOptions.IgnoreCase);
            if (idOnly.Success && long.TryParse(idOnly.Groups[1].Value, out id))
            {
                type = hintType == NCMTargetType.Auto ? NCMTargetType.Song : hintType;
                return true;
            }

            return false;
        }

        private static NCMTargetType ParseKindToken(string token)
        {
            switch ((token ?? string.Empty).ToLowerInvariant())
            {
                case "playlist": return NCMTargetType.Playlist;
                case "album":    return NCMTargetType.Album;
                case "artist":   return NCMTargetType.Artist;
                default:         return NCMTargetType.Song;
            }
        }

        // -----------------------------------------------------------------
        // Catalog Endpoints
        // -----------------------------------------------------------------

        public async Task<List<NCMSearchResultItem>> SearchAsync(
            string keyword,
            NCMSearchType searchType,
            int limit,
            CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(keyword))
                return new List<NCMSearchResultItem>();

            var payload = new Dictionary<string, object>
            {
                ["s"] = keyword.Trim(),
                ["type"] = (int)searchType,
                ["offset"] = 0,
                ["limit"] = Math.Max(1, Math.Min(50, limit)),
                ["total"] = true,
                ["csrf_token"] = string.Empty,
            };

            var json = await PostWeApiAsync("/weapi/cloudsearch/get/web", payload, ct);
            var result = NCMJson.AsDict(NCMJson.GetPath(json, "result"));
            var outList = new List<NCMSearchResultItem>();
            if (result == null) return outList;

            if (searchType == NCMSearchType.Song)
            {
                var songs = NCMJson.AsList(NCMJson.GetPath(result, "songs"));
                if (songs == null) return outList;
                foreach (object item in songs)
                {
                    var t = ParseTrackObject(NCMJson.AsDict(item));
                    if (t == null || t.songId <= 0) continue;
                    outList.Add(new NCMSearchResultItem
                    {
                        type = NCMSearchType.Song,
                        id = t.songId,
                        name = t.title,
                        subtitle = string.IsNullOrEmpty(t.album) ? t.artist : $"{t.artist} · {t.album}",
                        durationMs = t.durationMs,
                        fee = t.fee,
                        asTrack = t,
                    });
                }
            }
            else if (searchType == NCMSearchType.Playlist)
            {
                var lists = NCMJson.AsList(NCMJson.GetPath(result, "playlists"));
                if (lists == null) return outList;
                foreach (object item in lists)
                {
                    var d = NCMJson.AsDict(item);
                    if (d == null) continue;
                    long pid = NCMJson.GetLong(d, "id");
                    string name = NCMJson.GetString(d, "name");
                    string creator = NCMJson.GetString(d, "creator", "nickname");
                    int count = NCMJson.GetInt(d, "trackCount");
                    if (pid <= 0) continue;
                    outList.Add(new NCMSearchResultItem
                    {
                        type = NCMSearchType.Playlist,
                        id = pid,
                        name = name,
                        subtitle = $"{creator} · {count} 首",
                        trackCount = count,
                    });
                }
            }
            else if (searchType == NCMSearchType.Album)
            {
                var albums = NCMJson.AsList(NCMJson.GetPath(result, "albums"));
                if (albums == null) return outList;
                foreach (object item in albums)
                {
                    var d = NCMJson.AsDict(item);
                    if (d == null) continue;
                    long aid = NCMJson.GetLong(d, "id");
                    string name = NCMJson.GetString(d, "name");
                    string artist = NCMJson.GetString(d, "artist", "name");
                    int count = NCMJson.GetInt(d, "size");
                    if (aid <= 0) continue;
                    outList.Add(new NCMSearchResultItem
                    {
                        type = NCMSearchType.Album,
                        id = aid,
                        name = name,
                        subtitle = $"{artist} · {count} 首",
                        trackCount = count,
                    });
                }
            }

            return outList;
        }

        public async Task<NCMResolvedTarget> FetchPlaylistAsync(long playlistId, CancellationToken ct)
        {
            var payload = new Dictionary<string, object>
            {
                ["id"] = playlistId.ToString(CultureInfo.InvariantCulture),
                ["n"] = 100000,
                ["s"] = 0,
                ["csrf_token"] = string.Empty,
            };

            var root = await PostWeApiAsync("/weapi/v6/playlist/detail", payload, ct);
            var pl = NCMJson.AsDict(NCMJson.GetPath(root, "playlist"));
            if (pl == null)
                throw new InvalidOperationException("歌单解析失败，请检查歌单是否公开或 ID 是否正确: " + playlistId);

            string title = NCMJson.GetString(pl, "name");
            var orderedIds = new List<long>();
            var idSeen = new HashSet<long>();

            var trackIds = NCMJson.AsList(NCMJson.GetPath(pl, "trackIds"));
            if (trackIds != null)
            {
                foreach (object item in trackIds)
                {
                    long tid = NCMJson.GetLong(item, "id");
                    if (tid > 0 && idSeen.Add(tid))
                        orderedIds.Add(tid);
                }
            }

            var previewTracks = ParseTrackList(NCMJson.AsList(NCMJson.GetPath(pl, "tracks")));
            if (orderedIds.Count == 0)
            {
                foreach (var t in previewTracks)
                {
                    if (t.songId > 0 && idSeen.Add(t.songId))
                        orderedIds.Add(t.songId);
                }
            }

            List<NCMTrackEntry> resolved;
            if (orderedIds.Count > previewTracks.Count && orderedIds.Count > 0)
            {
                resolved = await FetchSongsByIdsAsync(orderedIds.ToArray(), ct);
            }
            else if (previewTracks.Count > 0)
            {
                resolved = previewTracks;
            }
            else
            {
                resolved = orderedIds.Count > 0
                    ? await FetchSongsByIdsAsync(orderedIds.ToArray(), ct)
                    : new List<NCMTrackEntry>();
            }

            return new NCMResolvedTarget
            {
                type = NCMTargetType.Playlist,
                id = playlistId,
                label = string.IsNullOrEmpty(title) ? "Playlist_" + playlistId : title,
                tracks = resolved,
            };
        }

        public async Task<NCMResolvedTarget> FetchAlbumAsync(long albumId, CancellationToken ct)
        {
            var payload = new Dictionary<string, object>
            {
                ["csrf_token"] = string.Empty,
            };
            var root = await PostWeApiAsync("/weapi/v1/album/" + albumId, payload, ct);
            var albumObj = NCMJson.AsDict(NCMJson.GetPath(root, "album"));
            string albumName = NCMJson.GetString(albumObj, "name");
            string albumCover = NCMJson.GetString(albumObj, "picUrl");

            var songs = ParseTrackList(NCMJson.AsList(NCMJson.GetPath(root, "songs")));
            foreach (var s in songs)
            {
                if (string.IsNullOrEmpty(s.album)) s.album = albumName;
                if (string.IsNullOrEmpty(s.coverUrl)) s.coverUrl = albumCover;
            }

            return new NCMResolvedTarget
            {
                type = NCMTargetType.Album,
                id = albumId,
                label = string.IsNullOrEmpty(albumName) ? "Album_" + albumId : albumName,
                tracks = songs,
            };
        }

        public async Task<NCMResolvedTarget> FetchArtistHotAsync(long artistId, CancellationToken ct)
        {
            var payload = new Dictionary<string, object>
            {
                ["csrf_token"] = string.Empty,
            };
            var root = await PostWeApiAsync("/weapi/v1/artist/" + artistId, payload, ct);
            string artistName = NCMJson.GetString(root, "artist", "name");
            var songs = ParseTrackList(NCMJson.AsList(NCMJson.GetPath(root, "hotSongs")));

            return new NCMResolvedTarget
            {
                type = NCMTargetType.Artist,
                id = artistId,
                label = string.IsNullOrEmpty(artistName) ? "Artist_" + artistId : artistName,
                tracks = songs,
            };
        }

        public async Task<List<NCMTrackEntry>> FetchSongsByIdsAsync(IList<long> ids, CancellationToken ct)
        {
            var outTracks = new List<NCMTrackEntry>();
            if (ids == null || ids.Count == 0) return outTracks;

            const int batchSize = 200;
            for (int offset = 0; offset < ids.Count; offset += batchSize)
            {
                ct.ThrowIfCancellationRequested();
                var chunk = new List<object>();
                int end = Math.Min(ids.Count, offset + batchSize);
                for (int i = offset; i < end; i++)
                {
                    chunk.Add(new Dictionary<string, object> { ["id"] = ids[i] });
                }

                var payload = new Dictionary<string, object>
                {
                    ["c"] = NCMJson.Stringify(chunk, false),
                    ["csrf_token"] = string.Empty,
                };

                var root = await PostWeApiAsync("/weapi/v3/song/detail", payload, ct);
                var parsed = ParseTrackList(NCMJson.AsList(NCMJson.GetPath(root, "songs")));
                outTracks.AddRange(parsed);
            }
            return outTracks;
        }

        // -----------------------------------------------------------------
        // Audio URL, Lyrics & File Download
        // -----------------------------------------------------------------

        public async Task<NCMAudioUrlResult> ResolveDownloadUrlAsync(
            long songId,
            NCMAudioQuality preferred,
            bool fallbackLower,
            bool fallbackOuter,
            CancellationToken ct)
        {
            var chain = BuildQualityChain(preferred, fallbackLower);
            NCMAudioUrlResult trialCandidate = null;

            foreach (string level in chain)
            {
                ct.ThrowIfCancellationRequested();
                var payload = new Dictionary<string, object>
                {
                    ["ids"] = "[" + songId.ToString(CultureInfo.InvariantCulture) + "]",
                    ["level"] = level,
                    ["encodeType"] = level == "lossless" ? "flac" : "mp3",
                    ["csrf_token"] = string.Empty,
                };

                var root = await PostWeApiAsync("/weapi/song/enhance/player/url/v1", payload, ct);
                var data = NCMJson.AsList(NCMJson.GetPath(root, "data"));
                if (data == null || data.Count == 0) continue;

                var item = NCMJson.AsDict(data[0]);
                if (item == null) continue;

                string url = NCMJson.GetString(item, "url");
                if (string.IsNullOrEmpty(url)) continue;

                bool isTrial = NCMJson.GetPath(item, "freeTrialInfo") != null;
                string ext = NCMJson.GetString(item, "type");
                if (string.IsNullOrEmpty(ext)) ext = "mp3";

                var res = new NCMAudioUrlResult
                {
                    url = url.Replace("http://", "https://"),
                    ext = ext.ToLowerInvariant(),
                    isTrial = isTrial,
                    bitrate = NCMJson.GetLong(item, "br"),
                };

                if (!isTrial) return res;
                if (trialCandidate == null) trialCandidate = res;
            }

            if (fallbackOuter)
            {
                string outerUrl = $"https://music.163.com/song/media/outer/url?id={songId}.mp3";
                if (await ProbeAudioUrlAsync(outerUrl, ct))
                {
                    return new NCMAudioUrlResult
                    {
                        url = outerUrl,
                        ext = "mp3",
                        isTrial = false,
                        bitrate = 128000,
                    };
                }
            }

            return trialCandidate ?? new NCMAudioUrlResult();
        }

        public async Task<NCMLyricPayload> FetchLyricsAsync(long songId, CancellationToken ct)
        {
            var payload = new Dictionary<string, object>
            {
                ["id"] = songId,
                ["lv"] = -1,
                ["kv"] = -1,
                ["tv"] = -1,
                ["csrf_token"] = string.Empty,
            };

            var root = await PostWeApiAsync("/weapi/song/lyric", payload, ct);
            bool noLyric = NCMJson.GetBool(root, "nolyric") || NCMJson.GetBool(root, "pureMusic");
            string primary = NCMJson.GetString(root, "lrc", "lyric");
            string trans = NCMJson.GetString(root, "tlyric", "lyric");

            return new NCMLyricPayload
            {
                primaryLrc = primary ?? string.Empty,
                translatedLrc = trans ?? string.Empty,
                noLyric = noLyric || string.IsNullOrWhiteSpace(primary),
            };
        }

        public async Task DownloadBinaryAsync(string url, string destAbsolutePath, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(url))
                throw new ArgumentException("下载地址为空", "url");

            string dir = Path.GetDirectoryName(destAbsolutePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmpPath = destAbsolutePath + ".downloading";

            using (var req = new HttpRequestMessage(HttpMethod.Get, url))
            {
                ApplyStandardHeaders(req, includeCookie: false);
                using (var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct))
                {
                    resp.EnsureSuccessStatusCode();
                    string ctype = resp.Content.Headers.ContentType != null
                        ? resp.Content.Headers.ContentType.MediaType ?? string.Empty
                        : string.Empty;
                    if (ctype.StartsWith("text/html", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidOperationException("服务器返回网页而非媒体文件，可能是版权/VIP限制。");

                    using (var net = await resp.Content.ReadAsStreamAsync())
                    using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        byte[] buf = new byte[65536];
                        int read;
                        while ((read = await net.ReadAsync(buf, 0, buf.Length, ct)) > 0)
                            await fs.WriteAsync(buf, 0, read, ct);
                    }
                }
            }

            if (File.Exists(destAbsolutePath)) File.Delete(destAbsolutePath);
            File.Move(tmpPath, destAbsolutePath);
        }

        // -----------------------------------------------------------------
        // QR Code Login & Account Profile
        // -----------------------------------------------------------------

        public async Task<NCMQrKeyResult> CreateQrLoginKeyAsync(CancellationToken ct)
        {
            int[] typesToTry = { 3, 1 };
            Exception lastErr = null;

            foreach (int qrType in typesToTry)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var payload = new Dictionary<string, object>
                    {
                        ["type"] = qrType,
                        ["noCheckToken"] = true,
                        ["csrf_token"] = string.Empty,
                    };

                    var raw = await PostWeApiRawAsync("/weapi/login/qrcode/unikey", payload, includeAuthCookie: false, ct);
                    int code = NCMJson.GetInt(raw.json, "code");
                    string unikey = NCMJson.GetString(raw.json, "unikey");
                    if (string.IsNullOrEmpty(unikey))
                        unikey = NCMJson.GetString(raw.json, "codekey");

                    if ((code == 200 || code == 0) && !string.IsNullOrEmpty(unikey))
                    {
                        return new NCMQrKeyResult
                        {
                            unikey = unikey,
                            qrUrl = "https://music.163.com/login?codekey=" + Uri.EscapeDataString(unikey),
                            qrType = qrType,
                        };
                    }

                    string msg = NCMJson.GetString(raw.json, "message");
                    if (string.IsNullOrEmpty(msg)) msg = NCMJson.GetString(raw.json, "msg");
                    lastErr = new InvalidOperationException($"获取登录二维码失败 (type={qrType}, code={code}): {msg}");
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastErr = ex;
                }
            }

            throw lastErr ?? new InvalidOperationException("未能获取网易云扫码登录 Key。");
        }

        public async Task<NCMQrPollResult> PollQrLoginAsync(string unikey, int qrType, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(unikey))
                throw new ArgumentException("unikey 不能为空", "unikey");

            var payload = new Dictionary<string, object>
            {
                ["key"] = unikey,
                ["type"] = qrType > 0 ? qrType : 3,
                ["noCheckToken"] = true,
                ["csrf_token"] = string.Empty,
            };

            var raw = await PostWeApiRawAsync("/weapi/login/qrcode/client/login", payload, includeAuthCookie: false, ct);
            int code = NCMJson.GetInt(raw.json, "code");
            string msg = NCMJson.GetString(raw.json, "message");
            if (string.IsNullOrEmpty(msg)) msg = NCMJson.GetString(raw.json, "msg");
            string nickname = NCMJson.GetString(raw.json, "nickname");

            string musicU = string.Empty;
            string csrf = string.Empty;
            if (code == 803)
            {
                musicU = ExtractCookieFromHeaders(raw.setCookies, "MUSIC_U");
                csrf = ExtractCookieFromHeaders(raw.setCookies, "__csrf");

                if (string.IsNullOrEmpty(musicU))
                {
                    string bodyCookie = NCMJson.GetString(raw.json, "cookie");
                    if (!string.IsNullOrEmpty(bodyCookie))
                        musicU = SanitizeCookieValue(bodyCookie);
                }
            }

            return new NCMQrPollResult
            {
                code = code,
                message = msg,
                nickname = nickname,
                musicU = musicU,
                csrf = csrf,
            };
        }

        public async Task<NCMAccountProfile> FetchAccountProfileAsync(CancellationToken ct)
        {
            if (string.IsNullOrEmpty(_musicU))
                return new NCMAccountProfile { isLoggedIn = false };

            var payload = new Dictionary<string, object>
            {
                ["csrf_token"] = string.Empty,
            };

            var raw = await PostWeApiRawAsync("/weapi/w/nuser/account/get", payload, includeAuthCookie: true, ct);
            var profile = NCMJson.AsDict(NCMJson.GetPath(raw.json, "profile"));
            var account = NCMJson.AsDict(NCMJson.GetPath(raw.json, "account"));
            if (profile == null)
                return new NCMAccountProfile { isLoggedIn = false };

            bool isAnon = account != null && NCMJson.GetBool(account, "anonimousUser");
            long uid = NCMJson.GetLong(profile, "userId");
            if (uid <= 0 && account != null) uid = NCMJson.GetLong(account, "id");
            string nickname = NCMJson.GetString(profile, "nickname");
            int vipType = NCMJson.GetInt(profile, "vipType");
            if (vipType <= 0 && account != null) vipType = NCMJson.GetInt(account, "vipType");

            return new NCMAccountProfile
            {
                isLoggedIn = !isAnon && uid > 0 && !string.IsNullOrEmpty(nickname),
                userId = uid,
                nickname = nickname,
                vipType = vipType,
            };
        }

        // -----------------------------------------------------------------
        // HTTP & Parsing Helpers
        // -----------------------------------------------------------------

        private sealed class WeApiRawResponse
        {
            public Dictionary<string, object> json;
            public List<string> setCookies;
        }

        private async Task<WeApiRawResponse> PostWeApiRawAsync(
            string path,
            Dictionary<string, object> payload,
            bool includeAuthCookie,
            CancellationToken ct)
        {
            string jsonBody = NCMJson.Stringify(payload, false);
            var encrypted = NCMWeApiCrypto.Encrypt(jsonBody);

            using (var req = new HttpRequestMessage(HttpMethod.Post, BaseUrl + path))
            {
                ApplyStandardHeaders(req, includeCookie: true, includeAuthCookie: includeAuthCookie);
                req.Content = new FormUrlEncodedContent(new[]
                {
                    new KeyValuePair<string, string>("params", encrypted.Key),
                    new KeyValuePair<string, string>("encSecKey", encrypted.Value),
                });

                using (var resp = await _http.SendAsync(req, ct))
                {
                    string body = await resp.Content.ReadAsStringAsync();
                    if (!resp.IsSuccessStatusCode)
                        throw new InvalidOperationException($"HTTP {(int)resp.StatusCode} ({path}): {Truncate(body, 160)}");

                    var parsed = NCMJson.ParseObject(body);
                    if (parsed == null)
                        throw new InvalidOperationException($"接口返回非 JSON 数据 ({path}): {Truncate(body, 160)}");

                    var cookies = new List<string>();
                    IEnumerable<string> setCookieValues;
                    if (resp.Headers.TryGetValues("Set-Cookie", out setCookieValues))
                        cookies.AddRange(setCookieValues);

                    return new WeApiRawResponse
                    {
                        json = parsed,
                        setCookies = cookies,
                    };
                }
            }
        }

        private async Task<Dictionary<string, object>> PostWeApiAsync(
            string path,
            Dictionary<string, object> payload,
            CancellationToken ct)
        {
            var raw = await PostWeApiRawAsync(path, payload, includeAuthCookie: true, ct);
            int code = NCMJson.GetInt(raw.json, "code");
            if (code != 200 && code != 0)
            {
                string msg = NCMJson.GetString(raw.json, "message");
                if (string.IsNullOrEmpty(msg)) msg = NCMJson.GetString(raw.json, "msg");
                throw new InvalidOperationException($"网易云接口错误 code={code}: {msg}");
            }
            return raw.json;
        }

        private async Task<string> ResolveRedirectUrlAsync(string shortUrl, CancellationToken ct)
        {
            try
            {
                using (var req = new HttpRequestMessage(HttpMethod.Get, shortUrl))
                {
                    ApplyStandardHeaders(req, includeCookie: false);
                    using (var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct))
                    {
                        return resp.RequestMessage != null && resp.RequestMessage.RequestUri != null
                            ? resp.RequestMessage.RequestUri.ToString()
                            : string.Empty;
                    }
                }
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        private async Task<bool> ProbeAudioUrlAsync(string url, CancellationToken ct)
        {
            try
            {
                using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    ApplyStandardHeaders(req, includeCookie: false);
                    req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(0, 64);
                    using (var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct))
                    {
                        if (!resp.IsSuccessStatusCode) return false;
                        string ctype = resp.Content.Headers.ContentType != null
                            ? resp.Content.Headers.ContentType.MediaType ?? string.Empty
                            : string.Empty;
                        if (ctype.StartsWith("text/", StringComparison.OrdinalIgnoreCase)) return false;
                        long? len = resp.Content.Headers.ContentLength;
                        return !len.HasValue || len.Value > 16;
                    }
                }
            }
            catch (Exception)
            {
                return false;
            }
        }

        private void ApplyStandardHeaders(HttpRequestMessage req, bool includeCookie, bool includeAuthCookie = true)
        {
            req.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
            req.Headers.TryAddWithoutValidation("Referer", BaseUrl + "/");
            req.Headers.TryAddWithoutValidation("Origin", BaseUrl);
            req.Headers.TryAddWithoutValidation("Accept", "*/*");
            req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");
            if (includeCookie)
            {
                string cookie = "os=pc; appver=2.9.7; channel=netease";
                if (includeAuthCookie && !string.IsNullOrEmpty(_musicU))
                    cookie += "; MUSIC_U=" + _musicU;
                req.Headers.TryAddWithoutValidation("Cookie", cookie);
            }
        }

        private static string ExtractCookieFromHeaders(IList<string> setCookies, string cookieName)
        {
            if (setCookies == null || setCookies.Count == 0 || string.IsNullOrEmpty(cookieName))
                return string.Empty;

            string pattern = @"(?:^|[;,\s])" + Regex.Escape(cookieName) + @"=([^;\s]+)";
            string found = string.Empty;
            foreach (string header in setCookies)
            {
                if (string.IsNullOrEmpty(header)) continue;
                var m = Regex.Match(header, pattern, RegexOptions.IgnoreCase);
                if (!m.Success) continue;
                string val = m.Groups[1].Value.Trim();
                if (!string.IsNullOrEmpty(val) && !val.Equals("deleted", StringComparison.OrdinalIgnoreCase))
                    found = val;
            }
            return found;
        }

        private static List<NCMTrackEntry> ParseTrackList(List<object> list)
        {
            var outList = new List<NCMTrackEntry>();
            if (list == null) return outList;
            foreach (object obj in list)
            {
                var entry = ParseTrackObject(NCMJson.AsDict(obj));
                if (entry != null && entry.songId > 0)
                    outList.Add(entry);
            }
            return outList;
        }

        private static NCMTrackEntry ParseTrackObject(Dictionary<string, object> d)
        {
            if (d == null) return null;
            long id = NCMJson.GetLong(d, "id");
            if (id <= 0) return null;

            string title = NCMJson.GetString(d, "name");
            var artistsArr = NCMJson.AsList(NCMJson.GetPath(d, "ar")) ?? NCMJson.AsList(NCMJson.GetPath(d, "artists"));
            var artistNames = new List<string>();
            if (artistsArr != null)
            {
                foreach (object a in artistsArr)
                {
                    string an = NCMJson.GetString(a, "name");
                    if (!string.IsNullOrEmpty(an)) artistNames.Add(an);
                }
            }

            var albumDict = NCMJson.AsDict(NCMJson.GetPath(d, "al")) ?? NCMJson.AsDict(NCMJson.GetPath(d, "album"));
            string albumName = NCMJson.GetString(albumDict, "name");
            string coverUrl = NCMJson.GetString(albumDict, "picUrl");
            int dt = NCMJson.GetInt(d, "dt");
            if (dt <= 0) dt = NCMJson.GetInt(d, "duration");
            int fee = NCMJson.GetInt(d, "fee");

            return new NCMTrackEntry
            {
                selected = true,
                songId = id,
                title = title,
                artist = string.Join(", ", artistNames),
                album = albumName,
                durationMs = dt,
                coverUrl = string.IsNullOrEmpty(coverUrl) ? string.Empty : coverUrl.Replace("http://", "https://"),
                fee = fee,
            };
        }

        private static List<string> BuildQualityChain(NCMAudioQuality preferred, bool fallbackLower)
        {
            var all = new[] { "lossless", "exhigh", "higher", "standard" };
            string target;
            switch (preferred)
            {
                case NCMAudioQuality.Lossless: target = "lossless"; break;
                case NCMAudioQuality.Higher:   target = "higher"; break;
                case NCMAudioQuality.Standard: target = "standard"; break;
                case NCMAudioQuality.ExHigh:
                default:                       target = "exhigh"; break;
            }

            var chain = new List<string> { target };
            if (!fallbackLower) return chain;

            int start = Array.IndexOf(all, target);
            for (int i = start + 1; i < all.Length; i++)
                chain.Add(all[i]);
            return chain;
        }

        private static string SanitizeCookieValue(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string s = raw.Trim();
            var m = Regex.Match(s, @"MUSIC_U=([^;\s]+)", RegexOptions.IgnoreCase);
            if (m.Success) return m.Groups[1].Value;
            return s.Replace(";", string.Empty).Replace("\r", string.Empty).Replace("\n", string.Empty);
        }

        private static string Truncate(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return string.Empty;
            return s.Length <= max ? s : s.Substring(0, max) + "...";
        }
    }
}

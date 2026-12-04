# NCM Music Downloader — 独立 Unity 一站式音乐下载与曲包配置插件

完全独立于任何播放器工程代码，零外部 DLL / Python 依赖，参考并扩展自 [codezjx/netease-cloud-music-dl](https://github.com/codezjx/netease-cloud-music-dl) 的网易云 WeAPI 协议与元数据管线。

## 核心能力

1. **一站式获取音频 + 专辑封面 + 双语歌词**
   - 支持直接粘贴网易云链接、App 分享文本、`163cn.tv` 短链或纯数字 ID（单曲 / 歌单 / 专辑 / 歌手热门）。
   - 支持在线关键词搜歌 / 搜歌单 / 搜专辑并勾选批量加入队列。
   - 同时下载音频（`320k / 192k / 128k / FLAC` 及自动降级）、独立高清专辑封面（`.jpg`）与原文 + 翻译歌词（`.lrc` / `.tr.lrc`）。
   - 内置纯 C# 二维码生成器，支持在 Unity 编辑器内直接使用手机网易云音乐 App **扫码登录**自动获取并本机私有保存 `MUSIC_U` Cookie（也保留手动填写入口）。
2. **开箱即用的一键封装配置**
   - 自动配置 Unity `AudioImporter`（关闭 `Load In Background`、设为 `DecompressOnLoad`）与封面 `TextureImporter`（关闭 Mipmap、启用压缩）。
   - 自动识别工程内字体，输出标准 `vams.bake/1` 曲包配置文件；若工程中存在 `Assets/VAMS/Configs`，自动同步写入，在播放器「曲包档位」下拉框中即可直接选中烘焙。
3. **兼容本地 MP3 / 外部 `ncm` CLI**
   - 内置纯 C# ID3v2 解析器，可扫描本地文件夹（如外部 `ncm` CLI 下载的 MP3）自动解包内嵌 `APIC` 专辑封面并匹配 LRC 歌词生成配置。

## 使用方法

1. 将 `unity/Assets/NCMDownloader/` 放入任意 Unity 工程 `Assets/` 目录。
2. 菜单栏打开 **`Tools / VAMS / Music Downloader`**。
3. 在「获取曲目」页粘贴网易云链接或搜索歌曲加入队列。
4. 在「队列与导出」页填写曲包名称，点击 **「一键下载并生成曲包配置」** 即可完成全部资源下载与配置生成。

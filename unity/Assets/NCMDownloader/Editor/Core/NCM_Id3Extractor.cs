using System;
using System.IO;
using System.Text;

namespace NCMDownloader
{
    public sealed class NCMId3Metadata
    {
        public string title = string.Empty;
        public string artist = string.Empty;
        public string album = string.Empty;
        public byte[] coverBytes;
        public string coverExt = ".jpg";
        public bool HasCover => coverBytes != null && coverBytes.Length > 32;
    }

    /// <summary>
    /// Pure C# ID3v2 parser (ID3v2.2 / v2.3 / v2.4) & LRC normalizer.
    /// Extracts embedded front-cover art from MP3 files downloaded via codezjx/netease-cloud-music-dl (`ncm`) or similar tools.
    /// </summary>
    public static class NCMId3Extractor
    {
        public static NCMId3Metadata ReadMp3Metadata(string mp3AbsolutePath)
        {
            var meta = new NCMId3Metadata();
            if (string.IsNullOrEmpty(mp3AbsolutePath) || !File.Exists(mp3AbsolutePath))
                return meta;

            try
            {
                using (var fs = new FileStream(mp3AbsolutePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.Length < 10) return meta;
                    byte[] header = new byte[10];
                    if (fs.Read(header, 0, 10) != 10) return meta;
                    if (header[0] != 'I' || header[1] != 'D' || header[2] != '3') return meta;

                    int major = header[3];
                    int flags = header[5];
                    int tagSize = ReadSynchsafeInt(header, 6);
                    if (tagSize <= 0 || tagSize > 32 * 1024 * 1024) return meta;

                    int bodyLen = (int)Math.Min(tagSize, fs.Length - 10);
                    byte[] body = new byte[bodyLen];
                    int readTotal = 0;
                    while (readTotal < bodyLen)
                    {
                        int n = fs.Read(body, readTotal, bodyLen - readTotal);
                        if (n <= 0) break;
                        readTotal += n;
                    }

                    int pos = 0;
                    // Optional extended header (bit 6)
                    if ((flags & 0x40) != 0 && readTotal >= 4)
                    {
                        int extSize = major == 4
                            ? ReadSynchsafeInt(body, 0)
                            : ReadBigEndianInt32(body, 0) + 4;
                        if (extSize > 0 && extSize < readTotal) pos = extSize;
                    }

                    int bestPicPriority = -1;
                    while (pos < readTotal)
                    {
                        if (body[pos] == 0) break; // Padding

                        string frameId;
                        int frameSize;
                        int headerBytes;

                        if (major == 2)
                        {
                            if (pos + 6 > readTotal) break;
                            frameId = Encoding.ASCII.GetString(body, pos, 3);
                            frameSize = (body[pos + 3] << 16) | (body[pos + 4] << 8) | body[pos + 5];
                            headerBytes = 6;
                        }
                        else if (major == 3 || major == 4)
                        {
                            if (pos + 10 > readTotal) break;
                            frameId = Encoding.ASCII.GetString(body, pos, 4);
                            frameSize = major == 4
                                ? ReadSynchsafeInt(body, pos + 4)
                                : ReadBigEndianInt32(body, pos + 4);
                            headerBytes = 10;
                        }
                        else break;

                        pos += headerBytes;
                        if (frameSize <= 0 || pos + frameSize > readTotal) break;

                        if (frameId == "TIT2" || frameId == "TT2")
                            meta.title = ReadTextFrame(body, pos, frameSize);
                        else if (frameId == "TPE1" || frameId == "TP1")
                            meta.artist = ReadTextFrame(body, pos, frameSize);
                        else if (frameId == "TALB" || frameId == "TAL")
                            meta.album = ReadTextFrame(body, pos, frameSize);
                        else if (frameId == "APIC" || frameId == "PIC")
                        {
                            if (TryExtractPicture(body, pos, frameSize, major == 2,
                                out byte[] img, out string ext, out int picType))
                            {
                                int prio = picType == 3 ? 2 : 1; // 3 = Front cover
                                if (prio > bestPicPriority)
                                {
                                    bestPicPriority = prio;
                                    meta.coverBytes = img;
                                    meta.coverExt = ext;
                                }
                            }
                        }

                        pos += frameSize;
                    }
                }
            }
            catch (Exception)
            {
                // Ignore corrupt ID3 blocks cleanly.
            }
            return meta;
        }

        public static string FormatLrcWithMetadata(string rawLrc, string title, string artist, string album)
        {
            if (string.IsNullOrWhiteSpace(rawLrc)) return string.Empty;

            string norm = rawLrc.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
            var sb = new StringBuilder(norm.Length + 96);

            bool hasTi = norm.IndexOf("[ti:", StringComparison.OrdinalIgnoreCase) >= 0;
            bool hasAr = norm.IndexOf("[ar:", StringComparison.OrdinalIgnoreCase) >= 0;
            bool hasAl = norm.IndexOf("[al:", StringComparison.OrdinalIgnoreCase) >= 0;

            if (!hasTi && !string.IsNullOrEmpty(title)) sb.AppendLine("[ti:" + title + "]");
            if (!hasAr && !string.IsNullOrEmpty(artist)) sb.AppendLine("[ar:" + artist + "]");
            if (!hasAl && !string.IsNullOrEmpty(album)) sb.AppendLine("[al:" + album + "]");
            sb.AppendLine(norm);
            return sb.ToString();
        }

        private static bool TryExtractPicture(
            byte[] buf,
            int offset,
            int len,
            bool isId3v22,
            out byte[] imageBytes,
            out string ext,
            out int picType)
        {
            imageBytes = null;
            ext = ".jpg";
            picType = 0;
            if (len < 6) return false;

            int end = offset + len;
            int enc = buf[offset];
            int p = offset + 1;

            string mime = string.Empty;
            if (isId3v22)
            {
                if (p + 3 >= end) return false;
                mime = Encoding.ASCII.GetString(buf, p, 3).ToLowerInvariant();
                p += 3;
            }
            else
            {
                int z = Array.IndexOf(buf, (byte)0, p, end - p);
                if (z < 0) return false;
                mime = Encoding.ASCII.GetString(buf, p, z - p).ToLowerInvariant();
                p = z + 1;
            }

            if (p >= end) return false;
            picType = buf[p];
            p++;

            // Skip null-terminated description (1 byte zero for Latin1/UTF-8, 2 byte zero for UTF-16).
            if (enc == 1 || enc == 2)
            {
                while (p + 1 < end)
                {
                    if (buf[p] == 0 && buf[p + 1] == 0) { p += 2; break; }
                    p += 2;
                }
            }
            else
            {
                int z = Array.IndexOf(buf, (byte)0, p, end - p);
                p = z >= 0 ? z + 1 : end;
            }

            if (p >= end) return false;
            int imgLen = end - p;
            if (imgLen < 32) return false;

            imageBytes = new byte[imgLen];
            Buffer.BlockCopy(buf, p, imageBytes, 0, imgLen);
            ext = DetectImageExt(imageBytes, mime);
            return true;
        }

        private static string DetectImageExt(byte[] bytes, string mimeHint)
        {
            if (bytes.Length >= 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47)
                return ".png";
            if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
                return ".jpg";
            if (!string.IsNullOrEmpty(mimeHint) && mimeHint.Contains("png"))
                return ".png";
            return ".jpg";
        }

        private static string ReadTextFrame(byte[] buf, int offset, int len)
        {
            if (len <= 1) return string.Empty;
            int enc = buf[offset];
            int textOffset = offset + 1;
            int textLen = len - 1;

            if (enc == 0)
            {
                var sb = new StringBuilder(textLen);
                for (int i = 0; i < textLen; i++)
                {
                    byte b = buf[textOffset + i];
                    if (b == 0) break;
                    sb.Append((char)b);
                }
                return sb.ToString().TrimEnd(' ');
            }

            Encoding decoder;
            switch (enc)
            {
                case 1:  decoder = Encoding.Unicode; break; // UTF-16 with BOM
                case 2:  decoder = Encoding.BigEndianUnicode; break;
                case 3:
                default: decoder = Encoding.UTF8; break;
            }

            if (enc == 1 && textLen >= 2)
            {
                if (buf[textOffset] == 0xFE && buf[textOffset + 1] == 0xFF)
                {
                    decoder = Encoding.BigEndianUnicode;
                    textOffset += 2;
                    textLen -= 2;
                }
                else if (buf[textOffset] == 0xFF && buf[textOffset + 1] == 0xFE)
                {
                    decoder = Encoding.Unicode;
                    textOffset += 2;
                    textLen -= 2;
                }
            }

            return decoder.GetString(buf, textOffset, Math.Max(0, textLen)).TrimEnd('\0', ' ');
        }

        private static int ReadSynchsafeInt(byte[] buf, int offset) =>
            ((buf[offset] & 0x7F) << 21) |
            ((buf[offset + 1] & 0x7F) << 14) |
            ((buf[offset + 2] & 0x7F) << 7) |
            (buf[offset + 3] & 0x7F);

        private static int ReadBigEndianInt32(byte[] buf, int offset) =>
            (buf[offset] << 24) |
            (buf[offset + 1] << 16) |
            (buf[offset + 2] << 8) |
            buf[offset + 3];
    }
}

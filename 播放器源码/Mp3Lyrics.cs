using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace LocalMusic
{
    internal static class Mp3Lyrics
    {
        public static LyricsContent Read(string path)
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new BinaryReader(stream))
            {
                byte[] header = reader.ReadBytes(10);
                if (header.Length != 10 || header[0] != 'I' || header[1] != 'D' || header[2] != '3')
                    return null;
                int version = header[3];
                if (version < 2 || version > 4 || (version == 2 && (header[5] & 0x40) != 0))
                    return null;
                int length = Number(header, 6, 4, 7);
                if (length <= 0 || length > 64 * 1024 * 1024 || length > stream.Length - 10)
                    return null;
                byte[] tag = reader.ReadBytes(length);
                bool unsync = (header[5] & 0x80) != 0;
                if (version < 4 && unsync)
                    tag = UndoUnsync(tag);
                return ReadFrames(tag, version, header[5], reader);
            }
        }

        private static LyricsContent ReadFrames(byte[] tag, int version, int flags, BinaryReader reader)
        {
            int cursor = 0;
            if (version >= 3 && (flags & 0x40) != 0 && tag.Length >= 4)
                cursor = version == 4 ? Number(tag, 0, 4, 7) : 4 + Number(tag, 0, 4, 8);
            int nameLength = version == 2 ? 3 : 4;
            int headerLength = version == 2 ? 6 : 10;
            LyricsContent fallback = null;
            while (cursor >= 0 && cursor <= tag.Length - headerLength && tag[cursor] != 0)
            {
                string name = Encoding.ASCII.GetString(tag, cursor, nameLength);
                int size = Number(tag, cursor + nameLength, version == 2 ? 3 : 4, version == 4 ? 7 : 8);
                int format = version == 2 ? 0 : tag[cursor + 9];
                cursor += headerLength;
                if (size < 0 || size > tag.Length - cursor)
                    break;
                bool isTimed = name == "SYLT" || name == "SLT";
                bool isPlain = name == "USLT" || name == "ULT";
                if (size > 0 && (isTimed || isPlain) && !IsCompressedOrEncrypted(version, format))
                {
                    var body = new byte[size];
                    Buffer.BlockCopy(tag, cursor, body, 0, size);
                    if (version == 4 && ((format & 0x02) != 0 || (flags & 0x80) != 0))
                        body = UndoUnsync(body);
                    int prefix = version == 3 && (format & 0x20) != 0 ? 1 : 0;
                    if (version == 4)
                        prefix = ((format & 0x40) != 0 ? 1 : 0) + ((format & 0x01) != 0 ? 4 : 0);
                    LyricsContent content = isTimed ? TimedFrame(body, prefix, reader) : PlainFrame(body, prefix);
                    if (content != null && content.Timed)
                        return content;
                    if (fallback == null)
                        fallback = content;
                }
                cursor += size;
            }
            return fallback;
        }

        private static bool IsCompressedOrEncrypted(int version, int format)
        {
            return (version == 3 && (format & 0xC0) != 0) || (version == 4 && (format & 0x0C) != 0);
        }

        private static LyricsContent PlainFrame(byte[] body, int prefix)
        {
            if (body.Length < prefix + 5)
                return null;
            byte encoding = body[prefix];
            int cursor = prefix + 4;
            Encoding codec = TextCodec(encoding);
            if (codec == null)
                return null;
            ReadString(body, ref cursor, encoding, ref codec);
            string text = ReadString(body, ref cursor, encoding, ref codec).Trim();
            if (text.Length == 0)
                return null;
            List<LyricLine> timed = LocalLyrics.Parse(text);
            if (timed.Count > 0)
                return new LyricsContent(timed, true, "内嵌同步歌词");
            var plain = text.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None)
                .Select(line => new LyricLine { Text = line.Trim() }).ToList();
            return new LyricsContent(plain, false, "内嵌歌词 · 无时间轴");
        }

        private static LyricsContent TimedFrame(byte[] body, int prefix, BinaryReader reader)
        {
            if (body.Length < prefix + 7 || (body[prefix + 5] != 0 && body[prefix + 5] != 1))
                return null;
            byte encoding = body[prefix];
            Encoding codec = TextCodec(encoding);
            if (codec == null)
                return null;
            int unit = body[prefix + 4];
            double scale = unit == 2 ? .001 : unit == 1 ? MpegFrameDuration(reader) : 0;
            if (scale <= 0)
                return null;
            int cursor = prefix + 6;
            ReadString(body, ref cursor, encoding, ref codec);
            var lines = new List<LyricLine>();
            while (cursor < body.Length)
            {
                string line = ReadString(body, ref cursor, encoding, ref codec).Trim();
                if (cursor > body.Length - 4)
                    break;
                double seconds = unchecked((uint)Number(body, cursor, 4, 8)) * scale;
                lines.Add(new LyricLine { Text = line, Seconds = seconds });
                cursor += 4;
            }
            return lines.Count == 0 ? null :
                new LyricsContent(lines.OrderBy(line => line.Seconds).ToList(), true, "内嵌同步歌词");
        }

        private static double MpegFrameDuration(BinaryReader reader)
        {
            long position = reader.BaseStream.Position;
            byte[] data = reader.ReadBytes(65536);
            reader.BaseStream.Position = position;
            int[] rates = { 44100, 48000, 32000 };
            for (int i = 0; i <= data.Length - 4; i++)
            {
                int version = (data[i + 1] >> 3) & 3;
                int layer = (data[i + 1] >> 1) & 3;
                int bitrate = data[i + 2] >> 4;
                int rate = (data[i + 2] >> 2) & 3;
                if (data[i] == 255 && (data[i + 1] & 0xE0) == 0xE0 && version != 1 &&
                    layer == 1 && bitrate > 0 && bitrate < 15 && rate < 3)
                {
                    int sampleRate = rates[rate] / (version == 3 ? 1 : version == 2 ? 2 : 4);
                    return (version == 3 ? 1152d : 576d) / sampleRate;
                }
            }
            return 0;
        }

        private static Encoding TextCodec(int selector)
        {
            switch (selector)
            {
                case 0: return Encoding.GetEncoding(28591);
                case 1: return Encoding.Unicode;
                case 2: return Encoding.BigEndianUnicode;
                case 3: return Encoding.UTF8;
                default: return null;
            }
        }

        private static string ReadString(byte[] data, ref int cursor, int selector, ref Encoding codec)
        {
            int width = selector == 1 || selector == 2 ? 2 : 1;
            int start = cursor;
            if (width == 2 && cursor + 1 < data.Length)
            {
                if (data[cursor] == 0xff && data[cursor + 1] == 0xfe)
                {
                    codec = Encoding.Unicode;
                    start += 2;
                }
                else if (data[cursor] == 0xfe && data[cursor + 1] == 0xff)
                {
                    codec = Encoding.BigEndianUnicode;
                    start += 2;
                }
            }
            int end = start;
            while (end <= data.Length - width)
            {
                if (data[end] == 0 && (width == 1 || data[end + 1] == 0))
                    break;
                end += width;
            }
            cursor = Math.Min(data.Length, end + width);
            return codec.GetString(data, start, end - start);
        }

        private static int Number(byte[] data, int offset, int count, int bits)
        {
            int result = 0;
            for (int i = 0; i < count; i++)
                result = unchecked((result << bits) | (data[offset + i] & ((1 << bits) - 1)));
            return result;
        }

        private static byte[] UndoUnsync(byte[] bytes)
        {
            using (var output = new MemoryStream(bytes.Length))
            {
                for (int i = 0; i < bytes.Length; i++)
                {
                    output.WriteByte(bytes[i]);
                    if (bytes[i] == 0xff && i + 1 < bytes.Length && bytes[i + 1] == 0)
                        i++;
                }
                return output.ToArray();
            }
        }
    }
}

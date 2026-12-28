using System.IO;
using System.Text;
using Tamarillo.Operations;

namespace Tamarillo.Engines
{
    /// <summary>Lossless metadata removal by copying only the image-bearing segments/chunks.</summary>
    internal static class MetadataStripper
    {
        private static readonly byte[] IccProfile = Encoding.ASCII.GetBytes("ICC_PROFILE\0");

        /// <summary>
        /// JPEG: drops APP1 (EXIF/XMP), APP2 other than the ICC profile (MPF, the index of extra pictures), APP12–APP15,
        /// APP13 (IPTC), COM and everything after the picture's end (extra pictures, motion clips); keeps JFIF, ICC and
        /// Adobe (APP14).
        /// </summary>
        public static void StripJpeg(string input, string output)
        {
            byte[] data = File.ReadAllBytes(input);
            if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8)
            {
                throw new OperationException("Este arquivo JPEG está corrompido.");
            }
            using (var target = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                target.WriteByte(0xFF);
                target.WriteByte(0xD8);
                int i = 2;
                while (i + 4 <= data.Length)
                {
                    if (data[i] != 0xFF)
                    {
                        throw new OperationException("Este arquivo JPEG está corrompido.");
                    }
                    byte marker = data[i + 1];
                    if (marker == 0xFF)
                    {
                        i++; // fill byte before a marker
                        continue;
                    }
                    if (marker == 0xD9)
                    {
                        break;
                    }
                    int length = (data[i + 2] << 8) | data[i + 3];
                    if (length < 2 || i + 2 + length > data.Length)
                    {
                        throw new OperationException("Este arquivo JPEG está corrompido.");
                    }
                    bool drop = marker == 0xE1 || marker == 0xED || marker == 0xFE || (marker >= 0xEC && marker <= 0xEF && marker != 0xEE)
                                || (marker == 0xE2 && !StartsWith(data, i + 4, length - 2, IccProfile));
                    if (!drop)
                    {
                        target.Write(data, i, 2 + length);
                    }
                    i += 2 + length;
                    if (marker == 0xDA)
                    {
                        // The scan's picture data, verbatim. A progressive file has more tables and scans after it.
                        int end = ScanEnd(data, i);
                        target.Write(data, i, end - i);
                        i = end;
                    }
                }
                if (i + 2 <= data.Length && data[i] == 0xFF && data[i + 1] == 0xD9)
                {
                    target.Write(data, i, 2); // end of image
                }
            }
        }

        /// <summary>
        /// Where a scan's data ends: at the marker that starts the next segment or ends the image. FF 00 (a stuffed
        /// byte) and restart markers belong to the data; so does any other pair no valid file has there, since
        /// decoders tolerate it. A file cut short ends with its data.
        /// </summary>
        private static int ScanEnd(byte[] data, int start)
        {
            for (int i = start; i + 1 < data.Length; i++)
            {
                if (data[i] != 0xFF)
                {
                    continue;
                }
                byte marker = data[i + 1];
                if (marker == 0xD9)
                {
                    return i;
                }
                // DHT, SOS, DQT, DNL, DRI, APPn, COM
                bool segment = marker == 0xC4 || (marker >= 0xDA && marker <= 0xDD) || (marker >= 0xE0 && marker <= 0xEF) || marker == 0xFE;
                if (segment && i + 4 <= data.Length)
                {
                    int length = (data[i + 2] << 8) | data[i + 3];
                    if (length >= 2 && i + 2 + length <= data.Length)
                    {
                        return i;
                    }
                }
            }
            return data.Length;
        }

        private static bool StartsWith(byte[] data, int offset, int length, byte[] prefix)
        {
            if (length < prefix.Length)
            {
                return false;
            }
            for (int i = 0; i < prefix.Length; i++)
            {
                if (data[offset + i] != prefix[i])
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>PNG: drops tEXt, zTXt, iTXt, eXIf and tIME chunks.</summary>
        public static void StripPng(string input, string output)
        {
            byte[] data = File.ReadAllBytes(input);
            if (data.Length < 8 || data[0] != 0x89 || data[1] != 0x50)
            {
                throw new OperationException("Este arquivo PNG está corrompido.");
            }
            using (var target = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                target.Write(data, 0, 8);
                int i = 8;
                while (i + 12 <= data.Length)
                {
                    int length = (data[i] << 24) | (data[i + 1] << 16) | (data[i + 2] << 8) | data[i + 3];
                    if (length < 0 || i + 12 + length > data.Length)
                    {
                        throw new OperationException("Este arquivo PNG está corrompido.");
                    }
                    string type = System.Text.Encoding.ASCII.GetString(data, i + 4, 4);
                    if (type != "tEXt" && type != "zTXt" && type != "iTXt" && type != "eXIf" && type != "tIME")
                    {
                        target.Write(data, i, 12 + length);
                    }
                    i += 12 + length;
                    if (type == "IEND")
                    {
                        break;
                    }
                }
            }
        }
    }
}

using System;

namespace AsteriskZoho
{
    internal static class AudioHelper
    {
        /// <summary>
        /// Detects the MIME type of audio data based on its header bytes.
        /// Defaults to "audio/wav" if unknown.
        /// </summary>
        public static string DetectMimeType(byte[] data)
        {
            if (data == null || data.Length < 4)
                return "application/octet-stream";

            // WAV (RIFF....WAVE)
            if (data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F')
                return "audio/wav";

            // MP3 (ID3 or MPEG frame sync)
            if (data[0] == 'I' && data[1] == 'D' && data[2] == '3')
                return "audio/mpeg";
            if (data[0] == 0xFF && (data[1] & 0xE0) == 0xE0)
                return "audio/mpeg";

            // OGG (OggS)
            if (data[0] == 'O' && data[1] == 'g' && data[2] == 'g' && data[3] == 'S')
                return "audio/ogg";

            // Default fallback
            return "audio/wav";
        }
    }
}

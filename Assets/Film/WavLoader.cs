using System;
using System.IO;
using System.Text;
using UnityEngine;

/// <summary>
/// Direct C# RIFF/WAVE PCM reader for local uncompressed .wav files (8/16/24/32-bit integer PCM and
/// 32-bit IEEE float). Bypasses UnityWebRequestMultimedia / FMOD file:// URI quirks on Android 14 /
/// Unity 6 while producing sample-exact AudioClips immediately on any platform.
/// </summary>
public static class WavLoader
{
    public static bool TryLoad(string path, out AudioClip clip, out string error)
    {
        clip = null;
        error = null;
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
        {
            error = "file not found";
            return false;
        }

        try
        {
            using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using BinaryReader br = new(fs, Encoding.ASCII);
            if (fs.Length < 44)
            {
                error = "file too small for WAV header";
                return false;
            }

            string riff = Encoding.ASCII.GetString(br.ReadBytes(4));
            if (riff != "RIFF")
            {
                error = $"not RIFF ({riff})";
                return false;
            }

            br.ReadUInt32(); // file size - 8
            string wave = Encoding.ASCII.GetString(br.ReadBytes(4));
            if (wave != "WAVE")
            {
                error = $"not WAVE ({wave})";
                return false;
            }

            ushort audioFormat = 0;
            ushort channels = 0;
            int sampleRate = 0;
            ushort bitsPerSample = 0;
            bool hasFmt = false;
            long dataOffset = -1;
            int dataBytes = 0;

            while (fs.Position + 8 <= fs.Length)
            {
                string chunkId = Encoding.ASCII.GetString(br.ReadBytes(4));
                uint chunkSize = br.ReadUInt32();
                long chunkStart = fs.Position;

                if (chunkId == "fmt ")
                {
                    if (chunkSize < 16 || chunkStart + chunkSize > fs.Length)
                    {
                        error = "truncated fmt chunk";
                        return false;
                    }

                    audioFormat = br.ReadUInt16();
                    channels = br.ReadUInt16();
                    sampleRate = br.ReadInt32();
                    br.ReadInt32(); // byteRate
                    br.ReadUInt16(); // blockAlign
                    bitsPerSample = br.ReadUInt16();

                    // WAVE_FORMAT_EXTENSIBLE (0xFFFE): read SubFormat GUID's first 2 bytes
                    if (audioFormat == 0xFFFE && chunkSize >= 40)
                    {
                        br.ReadUInt16(); // cbSize
                        br.ReadUInt16(); // validBitsPerSample
                        br.ReadUInt32(); // channelMask
                        audioFormat = br.ReadUInt16();
                    }

                    hasFmt = true;
                }
                else if (chunkId == "data")
                {
                    dataOffset = chunkStart;
                    long remaining = fs.Length - chunkStart;
                    dataBytes = (int)Math.Min(chunkSize, remaining);
                    if (hasFmt) break;
                }

                long next = chunkStart + chunkSize + (chunkSize & 1u);
                if (next <= chunkStart || next > fs.Length) break;
                fs.Position = next;
            }

            if (!hasFmt || dataOffset < 0 || dataBytes <= 0)
            {
                error = "missing fmt or data chunk";
                return false;
            }

            bool isPcm = audioFormat == 1;
            bool isFloat = audioFormat == 3 && bitsPerSample == 32;
            if ((!isPcm && !isFloat) || channels == 0 || channels > 8 || sampleRate <= 0)
            {
                error = $"unsupported WAV format={audioFormat} bits={bitsPerSample} ch={channels} hz={sampleRate}";
                return false;
            }

            int bytesPerSample = bitsPerSample / 8;
            if (bytesPerSample <= 0 || (isPcm && bytesPerSample > 4))
            {
                error = $"unsupported bitsPerSample={bitsPerSample}";
                return false;
            }

            int totalSamples = dataBytes / bytesPerSample;
            int frames = totalSamples / channels;
            if (frames <= 0)
            {
                error = "empty audio data";
                return false;
            }

            float[] samples = new float[frames * channels];
            fs.Position = dataOffset;
            byte[] raw = br.ReadBytes(frames * channels * bytesPerSample);
            int count = samples.Length;

            if (isFloat)
            {
                Buffer.BlockCopy(raw, 0, samples, 0, count * 4);
            }
            else if (bitsPerSample == 16)
            {
                const float scale = 1f / 32768f;
                for (int i = 0, b = 0; i < count; i++, b += 2)
                {
                    short v = (short)(raw[b] | (raw[b + 1] << 8));
                    samples[i] = v * scale;
                }
            }
            else if (bitsPerSample == 24)
            {
                const float scale = 1f / 8388608f;
                for (int i = 0, b = 0; i < count; i++, b += 3)
                {
                    int v = raw[b] | (raw[b + 1] << 8) | (raw[b + 2] << 16);
                    if ((v & 0x800000) != 0) v |= unchecked((int)0xFF000000);
                    samples[i] = v * scale;
                }
            }
            else if (bitsPerSample == 32)
            {
                const float scale = 1f / 2147483648f;
                for (int i = 0, b = 0; i < count; i++, b += 4)
                {
                    int v = raw[b] | (raw[b + 1] << 8) | (raw[b + 2] << 16) | (raw[b + 3] << 24);
                    samples[i] = v * scale;
                }
            }
            else if (bitsPerSample == 8)
            {
                const float scale = 1f / 128f;
                for (int i = 0; i < count; i++)
                {
                    samples[i] = (raw[i] - 128) * scale;
                }
            }
            else
            {
                error = $"unsupported PCM depth {bitsPerSample}";
                return false;
            }

            string clipName = Path.GetFileNameWithoutExtension(path);
            clip = AudioClip.Create(clipName, frames, channels, sampleRate, false);
            if (clip == null || !clip.SetData(samples, 0))
            {
                if (clip != null) UnityEngine.Object.Destroy(clip);
                clip = null;
                error = "AudioClip.SetData failed";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}

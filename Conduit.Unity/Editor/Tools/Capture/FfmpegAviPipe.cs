#nullable enable

using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Conduit
{
    // Streaming AVI needs no seek, frame index, or running byte count. Both payloads are 4-byte aligned.
    sealed class FfmpegAviPipe
    {
        readonly Stream input;
        readonly int channels;
        readonly int frameBytes;
        readonly byte[] videoChunk = Encoding.ASCII.GetBytes("00db\0\0\0\0");
        readonly byte[] audioChunk = Encoding.ASCII.GetBytes("01wb\0\0\0\0");

        internal FfmpegAviPipe(Stream input, int width, int height, int frameRate, int sampleRate, int channels)
        {
            this.input = input;
            this.channels = channels;
            frameBytes = checked(width * height * 4);
            BinaryPrimitives.WriteInt32LittleEndian(videoChunk.AsSpan(4), frameBytes);

            const int videoList = 4 + 8 + 56 + 8 + 40;
            const int audioList = 4 + 8 + 56 + 8 + 16;
            var sampleBytes = channels * sizeof(float);
            using var writer = new BinaryWriter(input, Encoding.ASCII, leaveOpen: true);
            Chunk("RIFF", -1);
            Tag("AVI ");
            Chunk("LIST", 4 + 8 + 56 + 8 + videoList + 8 + audioList);
            Tag("hdrl");
            Chunk("avih", 56);
            writer.Write(1_000_000 / frameRate);
            writer.Write(0L); // max bytes/sec and padding
            writer.Write(0x100); // AVIF_ISINTERLEAVED
            writer.Write(0L); // unknown frame count, no preroll
            writer.Write(2);
            writer.Write(frameBytes);
            writer.Write(width);
            writer.Write(height);
            writer.Write(0L);
            writer.Write(0L);

            StreamHeader(videoList, "vids", "RGBA", frameRate, 0);
            Chunk("strf", 40);
            writer.Write(40); // BITMAPINFOHEADER
            writer.Write(width);
            writer.Write(height);
            writer.Write((short)1);
            writer.Write((short)32);
            Tag("RGBA");
            writer.Write(frameBytes);
            writer.Write(0L);
            writer.Write(0L);

            StreamHeader(audioList, "auds", "\0\0\0\0", sampleRate, sampleBytes);
            Chunk("strf", 16);
            writer.Write((short)3); // WAVE_FORMAT_IEEE_FLOAT
            writer.Write((short)channels);
            writer.Write(sampleRate);
            writer.Write(sampleRate * sampleBytes);
            writer.Write((short)sampleBytes);
            writer.Write((short)32);

            Chunk("LIST", -1);
            Tag("movi");

            void Tag(string value) => writer.Write(value.AsSpan());

            void Chunk(string id, int size)
            {
                Tag(id);
                writer.Write(size);
            }

            void StreamHeader(int size, string type, string handler, int rate, int bytesPerSample)
            {
                Chunk("LIST", size);
                Tag("strl");
                Chunk("strh", 56);
                Tag(type);
                Tag(handler);
                writer.Write(0L); // flags, priority, language
                writer.Write(0); // initial frames
                writer.Write(1); // scale: one video frame or audio sample per tick
                writer.Write(rate);
                writer.Write(0L); // start and unknown length
                writer.Write(0); // suggested buffer size
                writer.Write(-1); // default quality
                writer.Write(bytesPerSample);
                writer.Write(0L); // frame rectangle
            }
        }

        internal void WriteFrame(ReadOnlySpan<byte> rgba, ReadOnlySpan<float> audio)
        {
            if (rgba.Length != frameBytes || audio.Length % channels != 0)
                throw new InvalidOperationException("FFmpeg received an incomplete video frame or audio sample.");

            input.Write(videoChunk, 0, videoChunk.Length);
            input.Write(rgba);
            WriteAudio(audio);
        }

        internal void WriteAudio(ReadOnlySpan<float> audio)
        {
            if (audio.IsEmpty)
                return;

            var pcm = MemoryMarshal.AsBytes(audio);
            BinaryPrimitives.WriteInt32LittleEndian(audioChunk.AsSpan(4), pcm.Length);
            input.Write(audioChunk, 0, audioChunk.Length);
            input.Write(pcm);
        }
    }
}

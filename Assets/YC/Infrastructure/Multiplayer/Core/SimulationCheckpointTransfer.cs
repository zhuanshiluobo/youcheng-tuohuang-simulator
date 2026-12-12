using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using YC.Application.Sessions;

namespace YC.Infrastructure.Multiplayer
{
    public sealed class SimulationCheckpointPart
    {
        public SimulationCheckpointEnvelope Envelope { get; }
        public int Offset { get; }
        public byte[] Payload { get; }
        internal SimulationCheckpointPart(SimulationCheckpointEnvelope envelope, int offset, byte[] payload)
        { Envelope = envelope; Offset = offset; Payload = payload; }
    }

    /// <summary>保存私有编码字节；信封、分片和原始字节的读出均为副本。</summary>
    public sealed class SimulationCheckpointEncodedTransfer
    {
        private readonly SimulationCheckpointEnvelope envelope;
        private readonly byte[] bytes;
        internal SimulationCheckpointEncodedTransfer(SimulationCheckpointEnvelope envelope, byte[] bytes)
        { this.envelope = envelope.Snapshot(); this.bytes = bytes; }
        public SimulationCheckpointEnvelope Envelope => envelope.Snapshot();
        public byte[] CopyEncodedBytes() => (byte[])bytes.Clone();
        public SimulationCheckpointPart PartAt(int offset)
        {
            if (offset < 0 || offset >= bytes.Length || offset % SimulationCheckpointTransfer.ChunkBytes != 0)
                throw new ArgumentOutOfRangeException(nameof(offset));
            var part = new byte[Math.Min(SimulationCheckpointTransfer.ChunkBytes, bytes.Length - offset)];
            Buffer.BlockCopy(bytes, offset, part, 0, part.Length);
            return new SimulationCheckpointPart(envelope.Snapshot(), offset, part);
        }
        public IEnumerable<SimulationCheckpointPart> Split()
        {
            for (int offset = 0; offset < bytes.Length; offset += SimulationCheckpointTransfer.ChunkBytes)
                yield return PartAt(offset);
        }
    }

    /// <summary>每个连接独立限制未确认数据，只有接收端确认后才释放发送窗口。</summary>
    public sealed class SimulationCheckpointSendWindow : IDisposable
    {
        public const int MaximumInFlightChunks = 8;
        public const int MaximumInFlightBytes = MaximumInFlightChunks * SimulationCheckpointTransfer.ChunkBytes;
        private readonly SimulationCheckpointEncodedTransfer transfer;
        private readonly int total;
        public int SentBytes { get; private set; }
        public int AcknowledgedBytes { get; private set; }
        public int TotalBytes => total;

        public SimulationCheckpointSendWindow(SimulationCheckpointEncodedTransfer transfer)
        {
            if (transfer == null) throw new ArgumentNullException(nameof(transfer));
            this.transfer = transfer;
            total = transfer.Envelope.EncodedByteCount;
        }

        public bool TryTake(out SimulationCheckpointPart part)
        {
            part = null;
            if (SentBytes >= total) return false;
            int nextLength = Math.Min(SimulationCheckpointTransfer.ChunkBytes, total - SentBytes);
            if (SentBytes - AcknowledgedBytes + nextLength > MaximumInFlightBytes) return false;
            part = transfer.PartAt(SentBytes);
            SentBytes += nextLength;
            return true;
        }

        public bool TryAcknowledge(int receivedBytes)
        {
            if (receivedBytes < 0 || receivedBytes > SentBytes ||
                receivedBytes != total && receivedBytes % SimulationCheckpointTransfer.ChunkBytes != 0) return false;
            if (receivedBytes > AcknowledgedBytes) AcknowledgedBytes = receivedBytes;
            return true;
        }

        public IEnumerable<SimulationCheckpointPart> Unacknowledged()
        {
            for (int offset = AcknowledgedBytes; offset < SentBytes; offset += SimulationCheckpointTransfer.ChunkBytes)
                yield return transfer.PartAt(offset);
        }
        public void Dispose() { }
    }

    public static class SimulationCheckpointTransfer
    {
        public const int ChunkBytes = 8 * 1024;
        public const int MaximumEncodedBytes = 16 * 1024 * 1024;
        public const int MaximumDecodedBytes = SimulationRecoveryCheckpointDto.MaximumUtf8Bytes;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly uint[] CrcTable = CreateCrcTable();

        public static SimulationCheckpointEncodedTransfer Encode(SimulationCheckpointEnvelope identity, string archiveJson)
        {
            if (identity == null || !identity.HasValidIdentity()) throw new ArgumentException("checkpoint_identity_invalid");
            if (string.IsNullOrEmpty(archiveJson)) throw new ArgumentException("checkpoint_archive_empty");
            int count = Utf8.GetByteCount(archiveJson);
            if (count > MaximumDecodedBytes) throw new ArgumentException("checkpoint_decoded_limit");
            var raw = Utf8.GetBytes(archiveJson);
            var envelope = identity.Snapshot(); envelope.DecodedByteCount = count;
            envelope.ArchiveDigest = Hash(raw);
            if (!string.IsNullOrEmpty(identity.ArchiveDigest) && identity.ArchiveDigest != envelope.ArchiveDigest)
                throw new ArgumentException("checkpoint_archive_digest_conflict");
            byte[] encoded;
            using (var output = new LimitedEncodedStream())
            {
                using (var gzip = new GZipStream(output, CompressionLevel.Optimal, true)) gzip.Write(raw, 0, raw.Length);
                encoded = output.ToArray();
            }
            envelope.EncodedByteCount = encoded.Length; envelope.EncodedDigest = Hash(encoded);
            if (!envelope.HasValidPayload()) throw new ArgumentException("checkpoint_encoded_limit");
            return new SimulationCheckpointEncodedTransfer(envelope, encoded);
        }

        public sealed class Assembler
        {
            private readonly SimulationCheckpointEnvelope expected;
            private SimulationCheckpointEnvelope envelope;
            private byte[] buffer;
            private int received;
            public Assembler(SimulationCheckpointEnvelope expectedIdentity)
            {
                if (expectedIdentity == null || !expectedIdentity.HasValidIdentity()) throw new ArgumentException("checkpoint_identity_invalid");
                expected = expectedIdentity.Snapshot();
            }
            public int BufferedBytes => received;
            public int ExpectedBytes => buffer?.Length ?? 0;
            public void Reset() { buffer = null; envelope = null; received = 0; }

            // 将最后一片的字节接收与 CPU 密集型解压校验拆分，允许客户端在后台线程完成 GZip/CRC32/SHA-256。
            public bool TryAppendReliableRaw(SimulationCheckpointEnvelope incoming, int offset, byte[] payload,
                out SimulationCheckpointEnvelope completedEnvelope, out byte[] completedEncodedBytes, out string faultCode)
            {
                completedEnvelope = null; completedEncodedBytes = null; faultCode = string.Empty;
                if (buffer == null && offset > 0)
                {
                    if (incoming == null || !incoming.HasValidPayload() || !SimulationCheckpointEnvelope.SameIdentity(expected, incoming) ||
                        !string.IsNullOrEmpty(expected.ArchiveDigest) && expected.ArchiveDigest != incoming.ArchiveDigest ||
                        payload == null || payload.Length == 0 || payload.Length > ChunkBytes ||
                        offset > incoming.EncodedByteCount - payload.Length || offset % ChunkBytes != 0 ||
                        payload.Length != Math.Min(ChunkBytes, incoming.EncodedByteCount - offset))
                        return Reject("checkpoint_chunk_conflict", out faultCode);
                    return true;
                }
                if (buffer == null || offset == received)
                {
                    if (incoming == null || !incoming.HasValidPayload()) return Reject("checkpoint_envelope_invalid", out faultCode);
                    if (!SimulationCheckpointEnvelope.SameIdentity(expected, incoming) ||
                        !string.IsNullOrEmpty(expected.ArchiveDigest) && expected.ArchiveDigest != incoming.ArchiveDigest)
                        return Reject("checkpoint_identity_mismatch", out faultCode);
                    if (payload == null || payload.Length == 0 || payload.Length > ChunkBytes || offset < 0 ||
                        offset > incoming.EncodedByteCount - payload.Length)
                        return Reject("checkpoint_chunk_invalid", out faultCode);
                    if (buffer == null)
                    {
                        if (offset != 0) return Reject("checkpoint_chunk_gap", out faultCode);
                        envelope = incoming.Snapshot(); buffer = new byte[envelope.EncodedByteCount];
                    }
                    if (!SimulationCheckpointEnvelope.SamePayload(envelope, incoming) || offset != received)
                        return Reject("checkpoint_chunk_conflict", out faultCode);
                    Buffer.BlockCopy(payload, 0, buffer, received, payload.Length); received += payload.Length;
                    if (received < buffer.Length) return true;
                    completedEnvelope = envelope.Snapshot();
                    completedEncodedBytes = buffer;
                    Reset();
                    return true;
                }
                if (incoming == null || !incoming.HasValidPayload() || !SimulationCheckpointEnvelope.SamePayload(envelope, incoming) ||
                    payload == null || payload.Length == 0 || payload.Length > ChunkBytes || offset < 0 ||
                    offset > incoming.EncodedByteCount - payload.Length || offset % ChunkBytes != 0 ||
                    payload.Length != Math.Min(ChunkBytes, incoming.EncodedByteCount - offset))
                    return Reject("checkpoint_chunk_conflict", out faultCode);
                if (offset > received) return true;
                if (offset + payload.Length > received) return Reject("checkpoint_chunk_conflict", out faultCode);
                for (int i = 0; i < payload.Length; i++)
                    if (buffer[offset + i] != payload[i]) return Reject("checkpoint_chunk_conflict", out faultCode);
                return true;
            }

            public static bool TryDecodeCompleted(SimulationCheckpointEnvelope completedEnvelope, byte[] encodedBytes,
                out string archiveJson, out string faultCode)
            {
                archiveJson = null; faultCode = string.Empty;
                if (completedEnvelope == null || encodedBytes == null || encodedBytes.Length != completedEnvelope.EncodedByteCount)
                { faultCode = "checkpoint_envelope_invalid"; return false; }
                try
                {
                    if (Hash(encodedBytes) != completedEnvelope.EncodedDigest) { faultCode = "checkpoint_encoded_digest_mismatch"; return false; }
                    if (encodedBytes.Length < 10 || encodedBytes[0] != 0x1f || encodedBytes[1] != 0x8b || encodedBytes[2] != 8 || encodedBytes[3] != 0)
                    { faultCode = "checkpoint_gzip_invalid"; return false; }
                    byte[] raw;
                    int rawLength;
                    using (var input = new MemoryStream(encodedBytes, false))
                    using (var gzip = new GZipStream(input, CompressionMode.Decompress))
                    using (var output = new MemoryStream())
                    {
                        var block = new byte[32 * 1024]; int read;
                        while ((read = gzip.Read(block, 0, block.Length)) != 0)
                        {
                            if (output.Length + read > MaximumDecodedBytes) { faultCode = "checkpoint_decoded_limit"; return false; }
                            if (output.Length + read > completedEnvelope.DecodedByteCount) { faultCode = "checkpoint_decoded_length_mismatch"; return false; }
                            output.Write(block, 0, read);
                        }
                        rawLength = (int)output.Length;
                        raw = output.GetBuffer();
                    }
                    if (rawLength != completedEnvelope.DecodedByteCount) { faultCode = "checkpoint_decoded_length_mismatch"; return false; }
                    if (ReadUInt32(encodedBytes, encodedBytes.Length - 8) != Crc32(raw, rawLength) ||
                        ReadUInt32(encodedBytes, encodedBytes.Length - 4) != (uint)rawLength)
                    { faultCode = "checkpoint_gzip_truncated_or_invalid"; return false; }
                    if (Hash(raw, rawLength) != completedEnvelope.ArchiveDigest) { faultCode = "checkpoint_archive_digest_mismatch"; return false; }
                    archiveJson = Utf8.GetString(raw, 0, rawLength);
                    return true;
                }
                catch (InvalidDataException) { faultCode = "checkpoint_gzip_invalid"; return false; }
                catch (IOException) { faultCode = "checkpoint_gzip_invalid"; return false; }
                catch (DecoderFallbackException) { faultCode = "checkpoint_utf8_invalid"; return false; }
            }

            // 运输重试允许已核验分片重复，也允许暂时跳过后续分片；不放宽原严格组装入口。
            public bool TryAppendReliable(SimulationCheckpointEnvelope incoming, int offset, byte[] payload, out string archiveJson, out string faultCode)
            {
                archiveJson = null; faultCode = string.Empty;
                if (buffer == null && offset > 0)
                {
                    if (incoming == null || !incoming.HasValidPayload() || !SimulationCheckpointEnvelope.SameIdentity(expected, incoming) ||
                        !string.IsNullOrEmpty(expected.ArchiveDigest) && expected.ArchiveDigest != incoming.ArchiveDigest ||
                        payload == null || payload.Length == 0 || payload.Length > ChunkBytes ||
                        offset > incoming.EncodedByteCount - payload.Length || offset % ChunkBytes != 0 ||
                        payload.Length != Math.Min(ChunkBytes, incoming.EncodedByteCount - offset))
                        return Reject("checkpoint_chunk_conflict", out faultCode);
                    return true;
                }
                if (buffer == null || offset == received) return TryAppend(incoming, offset, payload, out archiveJson, out faultCode);
                if (incoming == null || !incoming.HasValidPayload() || !SimulationCheckpointEnvelope.SamePayload(envelope, incoming) ||
                    payload == null || payload.Length == 0 || payload.Length > ChunkBytes || offset < 0 ||
                    offset > incoming.EncodedByteCount - payload.Length || offset % ChunkBytes != 0 ||
                    payload.Length != Math.Min(ChunkBytes, incoming.EncodedByteCount - offset))
                    return Reject("checkpoint_chunk_conflict", out faultCode);
                if (offset > received) return true;
                if (offset + payload.Length > received) return Reject("checkpoint_chunk_conflict", out faultCode);
                for (int i = 0; i < payload.Length; i++)
                    if (buffer[offset + i] != payload[i]) return Reject("checkpoint_chunk_conflict", out faultCode);
                return true;
            }

            public bool TryAppend(SimulationCheckpointEnvelope incoming, int offset, byte[] payload, out string archiveJson, out string faultCode)
            {
                archiveJson = null; faultCode = string.Empty;
                if (incoming == null || !incoming.HasValidPayload()) return Reject("checkpoint_envelope_invalid", out faultCode);
                if (!SimulationCheckpointEnvelope.SameIdentity(expected, incoming) ||
                    !string.IsNullOrEmpty(expected.ArchiveDigest) && expected.ArchiveDigest != incoming.ArchiveDigest)
                    return Reject("checkpoint_identity_mismatch", out faultCode);
                if (payload == null || payload.Length == 0 || payload.Length > ChunkBytes || offset < 0 ||
                    offset > incoming.EncodedByteCount - payload.Length)
                    return Reject("checkpoint_chunk_invalid", out faultCode);
                if (buffer == null)
                {
                    if (offset != 0) return Reject("checkpoint_chunk_gap", out faultCode);
                    envelope = incoming.Snapshot(); buffer = new byte[envelope.EncodedByteCount];
                }
                if (!SimulationCheckpointEnvelope.SamePayload(envelope, incoming) || offset != received)
                    return Reject("checkpoint_chunk_conflict", out faultCode);
                Buffer.BlockCopy(payload, 0, buffer, received, payload.Length); received += payload.Length;
                if (received < buffer.Length) return true;
                try
                {
                    if (Hash(buffer) != envelope.EncodedDigest) return Reject("checkpoint_encoded_digest_mismatch", out faultCode);
                    if (buffer[0] != 0x1f || buffer[1] != 0x8b || buffer[2] != 8 || buffer[3] != 0)
                        return Reject("checkpoint_gzip_invalid", out faultCode);
                    byte[] raw;
                    int rawLength;
                    using (var input = new MemoryStream(buffer, false))
                    using (var gzip = new GZipStream(input, CompressionMode.Decompress))
                    using (var output = new MemoryStream())
                    {
                        var block = new byte[32 * 1024]; int read;
                        while ((read = gzip.Read(block, 0, block.Length)) != 0)
                        {
                            // 按真实读取增量核限额，绝不按不可信解码长度预分配内存。
                            if (output.Length + read > MaximumDecodedBytes) return Reject("checkpoint_decoded_limit", out faultCode);
                            if (output.Length + read > envelope.DecodedByteCount) return Reject("checkpoint_decoded_length_mismatch", out faultCode);
                            output.Write(block, 0, read);
                        }
                        rawLength = (int)output.Length;
                        raw = output.GetBuffer();
                    }
                    if (rawLength != envelope.DecodedByteCount) return Reject("checkpoint_decoded_length_mismatch", out faultCode);
                    // 显式核gzip尾部，拒绝某些运行时会容忍的截断CRC/ISIZE。
                    if (ReadUInt32(buffer, buffer.Length - 8) != Crc32(raw, rawLength) || ReadUInt32(buffer, buffer.Length - 4) != (uint)rawLength)
                        return Reject("checkpoint_gzip_truncated_or_invalid", out faultCode);
                    if (Hash(raw, rawLength) != envelope.ArchiveDigest) return Reject("checkpoint_archive_digest_mismatch", out faultCode);
                    archiveJson = Utf8.GetString(raw, 0, rawLength); Reset(); return true;
                }
                catch (InvalidDataException) { return Reject("checkpoint_gzip_invalid", out faultCode); }
                catch (IOException) { return Reject("checkpoint_gzip_invalid", out faultCode); }
                catch (DecoderFallbackException) { return Reject("checkpoint_utf8_invalid", out faultCode); }
            }

            private bool Reject(string code, out string faultCode) { faultCode = code; Reset(); return false; }
        }

        private sealed class LimitedEncodedStream : Stream
        {
            private readonly MemoryStream buffer = new MemoryStream();
            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => buffer.Length;
            public override long Position { get => buffer.Position; set => throw new NotSupportedException(); }
            public byte[] ToArray() => buffer.ToArray();
            public override void Write(byte[] bytes, int offset, int count)
            {
                if (Position + count > MaximumEncodedBytes) throw new ArgumentException("checkpoint_encoded_limit");
                buffer.Write(bytes, offset, count);
            }
            public override void WriteByte(byte value)
            { if (Position >= MaximumEncodedBytes) throw new ArgumentException("checkpoint_encoded_limit"); buffer.WriteByte(value); }
            public override void Flush() => buffer.Flush();
            public override int Read(byte[] bytes, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            protected override void Dispose(bool disposing) { if (disposing) buffer.Dispose(); base.Dispose(disposing); }
        }

        private static string Hash(byte[] bytes) => Hash(bytes, bytes.Length);
        private static string Hash(byte[] bytes, int count)
        {
            using (var sha = SHA256.Create())
            {
                var digest = sha.ComputeHash(bytes, 0, count); var text = new StringBuilder(64);
                foreach (byte value in digest) text.Append(value.ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
                return text.ToString();
            }
        }
        private static uint ReadUInt32(byte[] bytes, int offset) => (uint)(bytes[offset] | bytes[offset + 1] << 8 | bytes[offset + 2] << 16 | bytes[offset + 3] << 24);
        private static uint Crc32(byte[] bytes, int count)
        {
            uint crc = uint.MaxValue;
            for (int i = 0; i < count; i++) crc = CrcTable[(crc ^ bytes[i]) & 255] ^ (crc >> 8);
            return ~crc;
        }
        private static uint[] CreateCrcTable()
        {
            var table = new uint[256];
            for (uint index = 0; index < table.Length; index++)
            { uint value = index; for (int bit = 0; bit < 8; bit++) value = (value & 1) != 0 ? 0xedb88320U ^ (value >> 1) : value >> 1; table[index] = value; }
            return table;
        }
    }
}

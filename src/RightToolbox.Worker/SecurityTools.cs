using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RightToolbox.Core;

namespace RightToolbox.Worker;

public static class SecurityTools
{
    private static readonly byte[] Magic = "RTLOCK01"u8.ToArray();
    private const byte FormatVersion = 1;
    private const int SaltSize = 16;
    private const int ChunkNonceSize = 12;
    private const int TagSize = 16;
    private const int Pbkdf2Iterations = 200_000;
    private const int ChunkSize = 1024 * 1024; // 1 MiB streaming AEAD blocks

    private sealed record LockMetadata(string FileName, long OriginalLength);

    public static WorkerEvent ToggleReadOnly(Invocation request)
    {
        var mode = request.Parameters.GetValueOrDefault("mode", "设为只读锁定");
        var rows = new List<ResultRow>();
        foreach (var path in request.Paths)
        {
            var attrs = File.GetAttributes(path);
            var isReadOnly = (attrs & FileAttributes.ReadOnly) != 0;
            var targetReadOnly = mode switch
            {
                "解除只读锁定" => false,
                "切换状态" => !isReadOnly,
                _ => true
            };
            File.SetAttributes(path, targetReadOnly ? (attrs | FileAttributes.ReadOnly) : (attrs & ~FileAttributes.ReadOnly));
            rows.Add(new ResultRow(Path.GetFileName(path), path, targetReadOnly ? "已只读锁定" : "已解除只读",
                targetReadOnly ? "文件已受只读属性保护" : "已恢复正常读写权限"));
        }
        return new WorkerEvent
        {
            Type = "result",
            Message = $"已完成 {rows.Count} 个文件的只读状态更新",
            Rows = rows.ToArray(),
            Outputs = request.Paths
        };
    }

    public static WorkerEvent EncryptFiles(Invocation request, Action<WorkerEvent> progress, CancellationToken cancellation)
    {
        var password = request.Parameters.GetValueOrDefault("password", "");
        if (string.IsNullOrEmpty(password)) throw new InvalidDataException("请输入锁定口令。");
        var removeSource = request.Parameters.GetValueOrDefault("removeSource", "false") == "true";

        var rows = new List<ResultRow>();
        var outputs = new List<string>();

        for (var index = 0; index < request.Paths.Length; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            var source = request.Paths[index];
            var output = PathRules.UniqueOutput(source, "", Path.GetExtension(source) + ".rtlock");
            var temporary = Path.Combine(Path.GetDirectoryName(output)!, ".righttoolbox-" + Guid.NewGuid().ToString("N") + ".tmp");

            try
            {
                EncryptSingleFile(source, temporary, password, cancellation);
                File.Move(temporary, output, false);
                if (removeSource)
                {
                    if ((File.GetAttributes(source) & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(source, File.GetAttributes(source) & ~FileAttributes.ReadOnly);
                    File.Delete(source);
                }
                outputs.Add(output);
                rows.Add(new ResultRow(Path.GetFileName(source), output, "已加密锁定",
                    removeSource ? "AES-256-GCM 加密完成（原件已移除）" : "AES-256-GCM 加密完成（原件保留）"));
                progress(new WorkerEvent { Message = Path.GetFileName(output), Current = index + 1, Total = request.Paths.Length, Outputs = [output] });
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }

        return new WorkerEvent
        {
            Type = "result",
            Message = $"已加密锁定 {rows.Count} 个文件",
            Rows = rows.ToArray(),
            Outputs = outputs.ToArray()
        };
    }

    public static WorkerEvent DecryptFiles(Invocation request, Action<WorkerEvent> progress, CancellationToken cancellation)
    {
        var password = request.Parameters.GetValueOrDefault("password", "");
        if (string.IsNullOrEmpty(password)) throw new InvalidDataException("请输入解锁口令。");
        var outputFolder = request.Parameters.GetValueOrDefault("outputFolder", "");

        var rows = new List<ResultRow>();
        var outputs = new List<string>();

        for (var index = 0; index < request.Paths.Length; index++)
        {
            cancellation.ThrowIfCancellationRequested();
            var source = request.Paths[index];
            var temporary = Path.Combine(string.IsNullOrWhiteSpace(outputFolder) ? Path.GetDirectoryName(source)! : Path.GetFullPath(outputFolder),
                ".righttoolbox-" + Guid.NewGuid().ToString("N") + ".tmp");
            Directory.CreateDirectory(Path.GetDirectoryName(temporary)!);

            try
            {
                var originalName = DecryptSingleFile(source, temporary, password, cancellation);
                PathRules.ValidateFileName(originalName);
                var stem = Path.GetFileNameWithoutExtension(originalName);
                var ext = Path.GetExtension(originalName);
                var targetDir = string.IsNullOrWhiteSpace(outputFolder) ? Path.GetDirectoryName(source)! : Path.GetFullPath(outputFolder);
                var candidate = Path.Combine(targetDir, originalName);
                var output = !File.Exists(candidate) && !Directory.Exists(candidate)
                    ? candidate
                    : PathRules.UniqueOutput(Path.Combine(targetDir, originalName), "_unlocked", ext, targetDir);

                File.Move(temporary, output, false);
                outputs.Add(output);
                rows.Add(new ResultRow(Path.GetFileName(source), output, "已解锁", "完整性校验通过并还原文件"));
                progress(new WorkerEvent { Message = Path.GetFileName(output), Current = index + 1, Total = request.Paths.Length, Outputs = [output] });
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }

        return new WorkerEvent
        {
            Type = "result",
            Message = $"已解锁 {rows.Count} 个加密文件",
            Rows = rows.ToArray(),
            Outputs = outputs.ToArray()
        };
    }

    private static void EncryptSingleFile(string source, string destination, string password, CancellationToken cancellation)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, 32);
        var baseNonce = RandomNumberGenerator.GetBytes(ChunkNonceSize);

        using var aes = new AesGcm(key, TagSize);
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);

        var meta = new LockMetadata(Path.GetFileName(source), input.Length);
        var metaBytes = JsonSerializer.SerializeToUtf8Bytes(meta, Wire.Json);

        output.Write(Magic);
        output.WriteByte(FormatVersion);
        output.Write(salt);
        output.Write(baseNonce);
        Span<byte> lenBuf = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(lenBuf, metaBytes.Length);
        output.Write(lenBuf);

        // Encrypt metadata at chunk index 0xFFFFFFFF (-1)
        WriteAeadBlock(aes, output, baseNonce, uint.MaxValue, isFinal: false, metaBytes);

        var buffer = new byte[ChunkSize];
        var plainCipher = new byte[ChunkSize];
        var tag = new byte[TagSize];
        var nonce = new byte[ChunkNonceSize];
        var aad = new byte[5];
        uint chunkIndex = 0;

        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            var read = ReadExactOrEof(input, buffer);
            var isFinal = read < ChunkSize || input.Position == input.Length;
            DeriveChunkNonce(baseNonce, chunkIndex, nonce);
            BinaryPrimitives.WriteUInt32LittleEndian(aad, chunkIndex);
            aad[4] = isFinal ? (byte)1 : (byte)0;

            aes.Encrypt(nonce, buffer.AsSpan(0, read), plainCipher.AsSpan(0, read), tag, aad);
            BinaryPrimitives.WriteInt32LittleEndian(lenBuf, read);
            output.Write(lenBuf);
            output.WriteByte(aad[4]);
            output.Write(tag);
            output.Write(plainCipher, 0, read);
            if (isFinal) break;
            chunkIndex++;
        }
    }

    private static string DecryptSingleFile(string source, string destination, string password, CancellationToken cancellation)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        var header = new byte[Magic.Length + 1 + SaltSize + ChunkNonceSize + 4];
        if (ReadExact(input, header) != header.Length) throw new InvalidDataException("加密文件头损坏或不完整。");
        if (!header.AsSpan(0, Magic.Length).SequenceEqual(Magic) || header[Magic.Length] != FormatVersion)
            throw new InvalidDataException("不是有效的 .rtlock 加密文件格式。");

        var salt = header.AsSpan(Magic.Length + 1, SaltSize);
        var baseNonce = header.AsSpan(Magic.Length + 1 + SaltSize, ChunkNonceSize).ToArray();
        var metaLen = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(Magic.Length + 1 + SaltSize + ChunkNonceSize, 4));
        if (metaLen <= 0 || metaLen > 65536) throw new InvalidDataException("加密文件元数据长度异常。");

        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, 32);
        using var aes = new AesGcm(key, TagSize);

        byte[] metaPlain;
        try
        {
            metaPlain = ReadAeadBlock(aes, input, baseNonce, uint.MaxValue, expectedFinal: false, metaLen);
        }
        catch (CryptographicException)
        {
            throw new InvalidDataException("口令错误或文件已被篡改。");
        }

        var meta = JsonSerializer.Deserialize<LockMetadata>(metaPlain, Wire.Json)
            ?? throw new InvalidDataException("加密文件元数据损坏。");

        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var lenAndFlag = new byte[5];
        var tag = new byte[TagSize];
        var cipher = new byte[ChunkSize];
        var plain = new byte[ChunkSize];
        var nonce = new byte[ChunkNonceSize];
        var aad = new byte[5];
        uint chunkIndex = 0;

        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            if (ReadExact(input, lenAndFlag) != 5) throw new InvalidDataException("加密文件数据块不完整。");
            var len = BinaryPrimitives.ReadInt32LittleEndian(lenAndFlag.AsSpan(0, 4));
            var isFinalByte = lenAndFlag[4];
            if (len < 0 || len > ChunkSize || (isFinalByte != 0 && isFinalByte != 1))
                throw new InvalidDataException("加密数据块长度无效。");
            if (ReadExact(input, tag) != TagSize) throw new InvalidDataException("加密校验标签不完整。");
            if (ReadExact(input, cipher.AsSpan(0, len)) != len) throw new InvalidDataException("加密密文块被截断。");

            DeriveChunkNonce(baseNonce, chunkIndex, nonce);
            BinaryPrimitives.WriteUInt32LittleEndian(aad, chunkIndex);
            aad[4] = isFinalByte;

            try
            {
                aes.Decrypt(nonce, cipher.AsSpan(0, len), tag, plain.AsSpan(0, len), aad);
            }
            catch (CryptographicException)
            {
                throw new InvalidDataException("口令错误或文件完整性校验失败。");
            }

            output.Write(plain, 0, len);
            if (isFinalByte == 1)
            {
                if (input.Position != input.Length || output.Length != meta.OriginalLength)
                    throw new InvalidDataException("加密文件尾部或总长度与元数据不符。");
                break;
            }
            chunkIndex++;
        }

        return meta.FileName;
    }

    private static void WriteAeadBlock(AesGcm aes, Stream output, byte[] baseNonce, uint chunkIndex, bool isFinal, byte[] data)
    {
        var nonce = new byte[ChunkNonceSize];
        DeriveChunkNonce(baseNonce, chunkIndex, nonce);
        var aad = new byte[5];
        BinaryPrimitives.WriteUInt32LittleEndian(aad, chunkIndex);
        aad[4] = isFinal ? (byte)1 : (byte)0;
        var cipher = new byte[data.Length];
        var tag = new byte[TagSize];
        aes.Encrypt(nonce, data, cipher, tag, aad);
        output.Write(tag);
        output.Write(cipher);
    }

    private static byte[] ReadAeadBlock(AesGcm aes, Stream input, byte[] baseNonce, uint chunkIndex, bool expectedFinal, int length)
    {
        var tag = new byte[TagSize];
        var cipher = new byte[length];
        if (ReadExact(input, tag) != TagSize || ReadExact(input, cipher) != length)
            throw new InvalidDataException("加密块数据不足。");
        var nonce = new byte[ChunkNonceSize];
        DeriveChunkNonce(baseNonce, chunkIndex, nonce);
        var aad = new byte[5];
        BinaryPrimitives.WriteUInt32LittleEndian(aad, chunkIndex);
        aad[4] = expectedFinal ? (byte)1 : (byte)0;
        var plain = new byte[length];
        aes.Decrypt(nonce, cipher, tag, plain, aad);
        return plain;
    }

    private static void DeriveChunkNonce(byte[] baseNonce, uint index, byte[] target)
    {
        Buffer.BlockCopy(baseNonce, 0, target, 0, ChunkNonceSize);
        var tail = BinaryPrimitives.ReadUInt32LittleEndian(target.AsSpan(ChunkNonceSize - 4, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(target.AsSpan(ChunkNonceSize - 4, 4), tail ^ index);
    }

    private static int ReadExactOrEof(Stream stream, byte[] buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = stream.Read(buffer, total, buffer.Length - total);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    private static int ReadExact(Stream stream, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = stream.Read(buffer[total..]);
            if (n == 0) break;
            total += n;
        }
        return total;
    }
}

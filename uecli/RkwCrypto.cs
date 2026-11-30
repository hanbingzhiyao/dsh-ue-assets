using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using CUE4Parse.Encryption.Aes;
using CUE4Parse.FileProvider.Vfs;
using CUE4Parse.GameTypes.Tencent.RocoKingdomWorld.Encryption.Algorithms;
using CUE4Parse.UE4.Pak;
using CUE4Parse.UE4.Pak.Objects;
using CUE4Parse.UE4.VirtualFileSystem;

namespace uecli;

/// <summary>
/// 补上 CUE4Parse 1.2.2 缺失的 SM4 分支。
///
/// 洛克王国世界的 54 个 _P.pak，其 index 的 CustomEncryptionData[0] 是 7 或 8，
/// 在策略表里对应「SM4 + keyId 2/3」。NuGet 版 CUE4Parse 的 _algorithms[1] 是
/// FConfigurableCryptoAlgorithmNotImplemented("SM4")，于是这些包全部挂不上，
/// 文件索引少 10570 个，蓝图/UMG/补丁资产全部读不到。
///
/// 本类通过 provider.CustomEncryption 委托接管解密（委托调用不会被 JIT 内联，
/// 比 patch 内部静态方法可靠），并自带一份 SM4 实现。SM4 的 S 盒用 master 分支
/// FConfigurableCryptoAlgorithmSM4._sbox —— 腾讯魔改过的表，不是标准国密 S 盒
/// （256 项里有重复值，故意不做成置换）。
/// </summary>
public static class RkwCrypto
{
    private static ReadOnlySpan<byte> Seed => "NRC_CRYPTO_OBFUSCATION_SEED2026\x07"u8;

    /// <summary>标准 SM4 S 盒，只用于自检引擎正确性。</summary>
    private static readonly byte[] StandardSBox =
    [
        0xd6, 0x90, 0xe9, 0xfe, 0xcc, 0xe1, 0x3d, 0xb7, 0x16, 0xb6, 0x14, 0xc2, 0x28, 0xfb, 0x2c, 0x05,
        0x2b, 0x67, 0x9a, 0x76, 0x2a, 0xbe, 0x04, 0xc3, 0xaa, 0x44, 0x13, 0x26, 0x49, 0x86, 0x06, 0x99,
        0x9c, 0x42, 0x50, 0xf4, 0x91, 0xef, 0x98, 0x7a, 0x33, 0x54, 0x0b, 0x43, 0xed, 0xcf, 0xac, 0x62,
        0xe4, 0xb3, 0x1c, 0xa9, 0xc9, 0x08, 0xe8, 0x95, 0x80, 0xdf, 0x94, 0xfa, 0x75, 0x8f, 0x3f, 0xa6,
        0x47, 0x07, 0xa7, 0xfc, 0xf3, 0x73, 0x17, 0xba, 0x83, 0x59, 0x3c, 0x19, 0xe6, 0x85, 0x4f, 0xa8,
        0x68, 0x6b, 0x81, 0xb2, 0x71, 0x64, 0xda, 0x8b, 0xf8, 0xeb, 0x0f, 0x4b, 0x70, 0x56, 0x9d, 0x35,
        0x1e, 0x24, 0x0e, 0x5e, 0x63, 0x58, 0xd1, 0xa2, 0x25, 0x22, 0x7c, 0x3b, 0x01, 0x21, 0x78, 0x87,
        0xd4, 0x00, 0x46, 0x57, 0x9f, 0xd3, 0x27, 0x52, 0x4c, 0x36, 0x02, 0xe7, 0xa0, 0xc4, 0xc8, 0x9e,
        0xea, 0xbf, 0x8a, 0xd2, 0x40, 0xc7, 0x38, 0xb5, 0xa3, 0xf7, 0xf2, 0xce, 0xf9, 0x61, 0x15, 0xa1,
        0xe0, 0xae, 0x5d, 0xa4, 0x9b, 0x34, 0x1a, 0x55, 0xad, 0x93, 0x32, 0x30, 0xf5, 0x8c, 0xb1, 0xe3,
        0x1d, 0xf6, 0xe2, 0x2e, 0x82, 0x66, 0xca, 0x60, 0xc0, 0x29, 0x23, 0xab, 0x0d, 0x53, 0x4e, 0x6f,
        0xd5, 0xdb, 0x37, 0x45, 0xde, 0xfd, 0x8e, 0x2f, 0x03, 0xff, 0x6a, 0x72, 0x6d, 0x6c, 0x5b, 0x51,
        0x8d, 0x1b, 0xaf, 0x92, 0xbb, 0xdd, 0xbc, 0x7f, 0x11, 0xd9, 0x5c, 0x41, 0x1f, 0x10, 0x5a, 0xd8,
        0x0a, 0xc1, 0x31, 0x88, 0xa5, 0xcd, 0x7b, 0xbd, 0x2d, 0x74, 0xd0, 0x12, 0xb8, 0xe5, 0xb4, 0xb0,
        0x89, 0x69, 0x97, 0x4a, 0x0c, 0x96, 0x77, 0x7e, 0x65, 0xb9, 0xf1, 0x09, 0xc5, 0x6e, 0xc6, 0x84,
        0x18, 0xf0, 0x7d, 0xec, 0x3a, 0xdc, 0x4d, 0x20, 0x79, 0xee, 0x5f, 0x3e, 0xd7, 0xcb, 0x39, 0x48
    ];

    /// <summary>腾讯魔改 S 盒（master 分支 FConfigurableCryptoAlgorithmSM4._sbox），实际解密用这张。</summary>
    private static readonly byte[] SBox =
    [
        0xD6, 0x90, 0xE9, 0xFE, 0xCC, 0xE1, 0x3D, 0xB7, 0x16, 0xB6, 0x14, 0xC2, 0x28, 0xFB, 0x2C, 0x05,
        0x2B, 0x67, 0x9A, 0x76, 0x2A, 0xBE, 0x04, 0xC3, 0xAA, 0x44, 0x13, 0x26, 0x49, 0x86, 0x06, 0x99,
        0x9C, 0x42, 0x50, 0xF4, 0x91, 0xEF, 0x98, 0x7A, 0x33, 0x54, 0x0B, 0x43, 0xED, 0xCF, 0xAC, 0x62,
        0xE4, 0xB3, 0x1C, 0xA9, 0xC9, 0x08, 0xE8, 0x95, 0x80, 0xDF, 0x94, 0xFA, 0x75, 0x8F, 0x3F, 0xA6,
        0x47, 0x07, 0xA7, 0xFC, 0xF3, 0x73, 0x17, 0xBA, 0x83, 0x59, 0x3C, 0x19, 0xE6, 0x85, 0x4F, 0xA8,
        0x68, 0x6B, 0x81, 0xB2, 0x71, 0x64, 0xDA, 0x8B, 0xF8, 0xEB, 0x0F, 0x4B, 0x70, 0x56, 0x9D, 0x35,
        0x1E, 0x24, 0x0E, 0x5E, 0x63, 0x58, 0xD1, 0xA2, 0x25, 0x22, 0x7C, 0x3B, 0x01, 0x21, 0x78, 0x87,
        0xD4, 0x00, 0x46, 0x57, 0x9F, 0xD3, 0x27, 0x52, 0x4C, 0x36, 0x02, 0xE7, 0xA0, 0xC4, 0xC8, 0x9E,
        0xEA, 0xBF, 0x8A, 0xD2, 0x40, 0xC7, 0x38, 0xB5, 0xE3, 0x39, 0x4A, 0x4D, 0x20, 0x0A, 0x90, 0x08,
        0x38, 0x57, 0xDE, 0x24, 0x45, 0xC0, 0x77, 0x0E, 0x65, 0xB9, 0x70, 0xC1, 0x10, 0x9B, 0x18, 0x5A,
        0xE0, 0x9C, 0xA3, 0xBC, 0x48, 0xE5, 0xD7, 0x05, 0x41, 0x34, 0x8D, 0x28, 0x82, 0x2E, 0x42, 0xC5,
        0x6F, 0xA1, 0x72, 0xE2, 0xD5, 0x12, 0x4E, 0x28, 0x73, 0x97, 0x6D, 0x37, 0x92, 0x8E, 0xAE, 0x95,
        0x7D, 0xBD, 0x4A, 0x21, 0x29, 0x9B, 0x6A, 0x8D, 0x0C, 0x16, 0x8E, 0xB0, 0x45, 0x05, 0xE7, 0xFA,
        0x7C, 0x5B, 0xCA, 0xA8, 0x30, 0x53, 0x96, 0xA9, 0x5E, 0x9B, 0x2F, 0xCC, 0x99, 0x46, 0x68, 0x40,
        0xE4, 0x4E, 0xD2, 0xC0, 0x20, 0x4A, 0x9F, 0xA5, 0x36, 0x60, 0x08, 0x1E, 0x9A, 0xE3, 0xF7, 0xFB,
        0x7E, 0xC1, 0x2C, 0x9D, 0x66, 0x33, 0xA8, 0x5F, 0xC9, 0xB2, 0x1B, 0x53, 0x7B, 0x84, 0x0E, 0x16
    ];

    private static readonly uint[] CK =
    [
        0x00070e15, 0x1c232a31, 0x383f464d, 0x545b6269,
        0x70777e85, 0x8c939aa1, 0xa8afb6bd, 0xc4cbd2d9,
        0xe0e7eef5, 0xfc030a11, 0x181f262d, 0x343b4249,
        0x50575e65, 0x6c737a81, 0x888f969d, 0xa4abb2b9,
        0xc0c7ced5, 0xdce3eaf1, 0xf8ff060d, 0x141b2229,
        0x30373e45, 0x4c535a61, 0x686f767d, 0x848b9299,
        0xa0a7aeb5, 0xbcc3cad1, 0xd8dfe6ed, 0xf4fb0209,
        0x10171e25, 0x2c333a41, 0x484f565d, 0x646b7279
    ];

    private static readonly uint[] FK = [0xa3b1bac6, 0x56aa3350, 0x677d9197, 0xb27022dc];

    private static readonly byte[][] KeyMaterial =
    [
        [0xDF, 0x1B, 0x06, 0x73, 0xB2, 0xF4, 0x1A, 0x73, 0x5B, 0xC4, 0xCE, 0x06, 0x84, 0xDC, 0x6F, 0x15,
         0xAD, 0x4F, 0xC6, 0x84, 0xF6, 0x88, 0xB4, 0x74, 0x54, 0x32, 0x19, 0x34, 0xEA, 0xB3, 0x7A, 0xFF],
        [0x7C, 0xE3, 0x61, 0x9C, 0xC9, 0x04, 0xE1, 0xFE, 0xE2, 0xEE, 0x03, 0x77, 0xBB, 0xDE, 0xC0, 0xE5,
         0xBC, 0xB7, 0x61, 0xE8, 0xFC, 0xCF, 0x8E, 0x81, 0x62, 0x03, 0x21, 0x55, 0x4A, 0x96, 0x41, 0xF7],
        [0xE0, 0x8E, 0x51, 0x6E, 0xB7, 0xA3, 0x88, 0x8E, 0xAD, 0x93, 0x8C, 0xD6, 0xAA, 0x9C, 0x82, 0x8A,
         0x25, 0x85, 0x87, 0x7E, 0xAB, 0x46, 0xC9, 0x69, 0x4A, 0x62, 0x5D, 0x1B, 0xA2, 0xFF, 0x05, 0x9F],
        [0x60, 0xD2, 0xF9, 0x57, 0x8A, 0x03, 0x22, 0xED, 0x62, 0x31, 0xED, 0xC8, 0xD7, 0x5D, 0x03, 0x2E,
         0x80, 0x54, 0x33, 0x9D, 0x37, 0x13, 0x2F, 0x6F, 0x52, 0xBA, 0xAB, 0xA6, 0xFE, 0xEA, 0x11, 0x55],
        [0x23, 0x68, 0xF2, 0x14, 0xED, 0xD0, 0xF1, 0x8B, 0xC0, 0x10, 0x34, 0xCF, 0x99, 0x62, 0x0F, 0x5D,
         0x64, 0x0D, 0x60, 0x23, 0x48, 0x0A, 0x90, 0x87, 0x19, 0xD4, 0x9F, 0x5E, 0xC5, 0xC4, 0x7C, 0xA3]
    ];

    private readonly record struct Strategy(byte KeyId, byte AlgorithmId);

    private static readonly Strategy[] Strategies = BuildTable(9, KeyMaterial.Length);
    private static readonly FConfigurableCryptoAlgorithmAES AesAlgo = new();
    private static readonly FConfigurableCryptoAlgorithmMLE MleAlgo = new();

    private const byte FileBasedKeyId = 0x80;

    private static Strategy[] BuildTable(int algorithmCount, int keyCount)
    {
        // [0] = 默认 AES，之后每个算法跟 keyId 1..keyCount-1 加一个 0x80（按文件名派生）
        var strategies = new Strategy[1 + algorithmCount * keyCount];
        var index = 0;
        strategies[index++] = new(0, 0);
        for (byte algorithmId = 0; algorithmId < algorithmCount; algorithmId++)
        {
            for (byte keyId = 1; keyId < keyCount; keyId++)
                strategies[index++] = new(keyId, algorithmId);
            strategies[index++] = new(FileBasedKeyId, algorithmId);
        }

        return strategies;
    }

    // ---------- SM4 ----------

    private static uint Tau(uint a, byte[] sbox) =>
        ((uint) sbox[a >> 24] << 24) | ((uint) sbox[(a >> 16) & 0xFF] << 16) |
        ((uint) sbox[(a >> 8) & 0xFF] << 8) | sbox[a & 0xFF];

    private static uint LAp(uint b) => b ^ BitOperations.RotateLeft(b, 13) ^ BitOperations.RotateLeft(b, 23);
    private static uint LApTrans(uint z, byte[] sbox) => LAp(Tau(z, sbox));

    private static uint Lf(uint b) => b ^ BitOperations.RotateLeft(b, 2) ^ BitOperations.RotateLeft(b, 10)
                                      ^ BitOperations.RotateLeft(b, 18) ^ BitOperations.RotateLeft(b, 24);

    private static uint Tf(uint z, byte[] sbox) => Lf(Tau(z, sbox));

    /// <summary>轮密钥按倒序生成（rk[31] 先算），配合 ProcessBlock 的正序取用即得解密方向。</summary>
    private static void ExpandKey(ReadOnlySpan<byte> key, Span<uint> rk, byte[] sbox)
    {
        var k0 = BinaryPrimitives.ReadUInt32BigEndian(key) ^ FK[0];
        var k1 = BinaryPrimitives.ReadUInt32BigEndian(key[4..]) ^ FK[1];
        var k2 = BinaryPrimitives.ReadUInt32BigEndian(key[8..]) ^ FK[2];
        var k3 = BinaryPrimitives.ReadUInt32BigEndian(key[12..]) ^ FK[3];

        rk[31] = k0 ^ LApTrans(k1 ^ k2 ^ k3 ^ CK[0], sbox);
        rk[30] = k1 ^ LApTrans(k2 ^ k3 ^ rk[31] ^ CK[1], sbox);
        rk[29] = k2 ^ LApTrans(k3 ^ rk[31] ^ rk[30] ^ CK[2], sbox);
        rk[28] = k3 ^ LApTrans(rk[31] ^ rk[30] ^ rk[29] ^ CK[3], sbox);
        for (var i = 27; i >= 0; --i)
            rk[i] = rk[i + 4] ^ LApTrans(rk[i + 3] ^ rk[i + 2] ^ rk[i + 1] ^ CK[31 - i], sbox);
    }

    private static void ProcessBlock(ReadOnlySpan<uint> rk, ReadOnlySpan<byte> input, Span<byte> output, byte[] sbox)
    {
        var x0 = BinaryPrimitives.ReadUInt32BigEndian(input);
        var x1 = BinaryPrimitives.ReadUInt32BigEndian(input[4..]);
        var x2 = BinaryPrimitives.ReadUInt32BigEndian(input[8..]);
        var x3 = BinaryPrimitives.ReadUInt32BigEndian(input[12..]);

        for (var i = 0; i < 32; i += 4)
        {
            x0 ^= Tf(x1 ^ x2 ^ x3 ^ rk[i], sbox);
            x1 ^= Tf(x2 ^ x3 ^ x0 ^ rk[i + 1], sbox);
            x2 ^= Tf(x3 ^ x0 ^ x1 ^ rk[i + 2], sbox);
            x3 ^= Tf(x0 ^ x1 ^ x2 ^ rk[i + 3], sbox);
        }

        BinaryPrimitives.WriteUInt32BigEndian(output, x3);
        BinaryPrimitives.WriteUInt32BigEndian(output[4..], x2);
        BinaryPrimitives.WriteUInt32BigEndian(output[8..], x1);
        BinaryPrimitives.WriteUInt32BigEndian(output[12..], x0);
    }

    /// <summary>按指定 S 盒做 SM4 解密；输入长度须为 16 的倍数。</summary>
    public static byte[] Sm4DecryptWith(byte[] ciphertext, ReadOnlyMemory<byte> key, byte[] sbox)
    {
        var output = new byte[ciphertext.Length];
        Span<uint> rk = stackalloc uint[32];
        ExpandKey(key.Span[..16], rk, sbox);
        for (var i = 0; i + 16 <= ciphertext.Length; i += 16)
            ProcessBlock(rk, ciphertext.AsSpan(i, 16), output.AsSpan(i, 16), sbox);
        return output;
    }

    public static byte[] Sm4Decrypt(byte[] ciphertext, ReadOnlyMemory<byte> key) =>
        Sm4DecryptWith(ciphertext, key, SBox);

    /// <summary>用标准 S 盒跑 GB/T 32907 测试向量，验证引擎本身。</summary>
    public static bool SelfTest(out string detail)
    {
        var key = Convert.FromHexString("0123456789abcdeffedcba9876543210");
        var cipher = Convert.FromHexString("681edf34d206965e86b3e94f536e4246");
        var plain = Convert.ToHexString(Sm4DecryptWith(cipher, key, StandardSBox)).ToLowerInvariant();
        detail = $"sm4 engine selftest = {plain}";
        return plain == "0123456789abcdeffedcba9876543210";
    }

    // ---------- key 派生 ----------

    private static byte[] DeriveKey(byte[] keyMaterial)
    {
        var outputKey = new byte[keyMaterial.Length];
        var processed = 0;
        byte round = 0;

        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        while (processed != outputKey.Length)
        {
            sha1.AppendData(keyMaterial);
            sha1.AppendData(Seed);
            sha1.AppendData(new ReadOnlySpan<byte>(ref round));

            var hash = sha1.GetHashAndReset();
            var size = Math.Min(outputKey.Length - processed, hash.Length);
            hash.AsSpan(0, size).CopyTo(outputKey.AsSpan(processed, size));

            round++;
            processed += size;
        }

        return outputKey;
    }

    private static byte[] DeriveFileNameKey(string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName).ToLowerInvariant();
        var encoded = Encoding.Unicode.GetBytes(name);

        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        sha1.AppendData(encoded);
        sha1.AppendData(Seed[..16]);
        var shaDigest = sha1.GetCurrentHash();

        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        md5.AppendData(shaDigest);
        md5.AppendData(Seed[16..]);
        var xorKey = md5.GetCurrentHash();

        var outputKey = new byte[32];
        for (var i = 0; i < 16; i++)
            outputKey[i] = (byte) (xorKey[i] ^ Seed[i]);
        for (var i = 0; i < 16; i++)
            outputKey[16 + i] = (byte) (xorKey[i] ^ Seed[Seed.Length - i - 1]);

        return outputKey;
    }

    // ---------- 分发 ----------

    private static byte[] Run(byte[] ciphertext, byte strategyIndex, FAesKey? masterKey, string? fileName, bool chunked)
    {
        if (strategyIndex >= Strategies.Length)
            throw new ArgumentOutOfRangeException(nameof(strategyIndex), strategyIndex, "Invalid crypto strategy index");

        var strategy = Strategies[strategyIndex];
        var key = strategy.KeyId switch
        {
            0 => masterKey?.Key ?? throw new ArgumentNullException(nameof(masterKey)),
            FileBasedKeyId => DeriveFileNameKey(fileName ?? throw new ArgumentNullException(nameof(fileName))),
            _ => DeriveKey(KeyMaterial[strategy.KeyId - 1])
        };

        return strategy.AlgorithmId switch
        {
            0 => AesAlgo.Decrypt(ciphertext, key),
            1 => Sm4Decrypt(ciphertext, key),
            2 => chunked ? MleAlgo.DecryptChunked(ciphertext, key) : MleAlgo.Decrypt(ciphertext, key),
            _ => throw new NotSupportedException($"Algorithm id {strategy.AlgorithmId} not implemented")
        };
    }

    /// <summary>
    /// 复刻 CUE4Parse 的 RocoKingdomWorldAes.RocoKingdomWorldDecrypt。
    /// CustomEncryption 委托不会被 JIT 内联，因此这是覆盖官方实现最稳的入口。
    /// </summary>
    public static byte[] Decrypt(byte[] bytes, int beginOffset, int count, bool isIndex, IAesVfsReader reader,
        object? customData = null)
    {
        if (bytes.Length < beginOffset + count)
            throw new IndexOutOfRangeException("beginOffset + count is larger than the length of bytes");
        if (count % 16 != 0)
            throw new ArgumentException("count must be a multiple of 16");
        if (reader.AesKey == null)
            throw new NullReferenceException("reader.AesKey");

        var ciphertext = new byte[count];
        Buffer.BlockCopy(bytes, beginOffset, ciphertext, 0, count);

        if (customData is FPakCustomEncryptionData { Entry: var entry })
        {
            return entry.IsCompressed
                ? Run(ciphertext, (byte) entry.CustomData, reader.AesKey, entry.Name, false)
                : Run(ciphertext, (byte) entry.CustomData, reader.AesKey, entry.Name, true);
        }

        var strategyIndex = (reader as PakFileReader)?.Info.CustomEncryptionData[0] ?? 0;
        return Run(ciphertext, strategyIndex, reader.AesKey, reader.Name, false);
    }

    public static void Install(AbstractVfsFileProvider provider)
    {
        provider.CustomEncryption = Decrypt;
    }
}

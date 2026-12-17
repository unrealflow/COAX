using System.Buffers.Binary;

namespace Coax.Desktop.Services.Superagent;

/// <summary>
/// BLAKE3 的单块实现：只覆盖 ≤1024 字节的输入（Grok 记忆目录名用 8 位十六进制摘要，
/// 输入是 <c>org/repo</c> 或规范路径，长度远小于一个 chunk）。
/// <para>算法结构对齐官方参考实现的 <c>compress</c> + chunk/root 标志；输出前 32 字节。</para>
/// </summary>
internal static class Blake3
{
    public const int MaxInputBytes = 1024;

    private static readonly uint[] IV =
    [
        0x6A09E667, 0xBB67AE85, 0x3C6EF372, 0xA54FF53A,
        0x510E527F, 0x9B05688C, 0x1F83D9AB, 0x5BE0CD19,
    ];

    private static readonly byte[] MessagePermutation =
        [2, 6, 3, 10, 7, 0, 4, 13, 1, 11, 12, 5, 9, 14, 15, 8];

    private const uint ChunkStart = 1;
    private const uint ChunkEnd = 2;
    private const uint Root = 8;

    /// <summary>计算 ≤1024 字节输入的 BLAKE3 摘要（32 字节）。</summary>
    public static byte[] Hash(ReadOnlySpan<byte> input)
    {
        if (input.Length > MaxInputBytes)
            throw new ArgumentOutOfRangeException(nameof(input), "BLAKE3 single-chunk input exceeds 1024 bytes");

        var blockCount = Math.Max(1, (input.Length + 63) / 64);
        Span<uint> cv = stackalloc uint[8];
        IV.AsSpan().CopyTo(cv);

        Span<uint> block = stackalloc uint[16];
        Span<uint> state = stackalloc uint[16];
        for (var blockIndex = 0; blockIndex < blockCount; blockIndex++)
        {
            var start = blockIndex * 64;
            var blockLen = Math.Clamp(input.Length - start, 0, 64);
            block.Clear();
            for (var word = 0; word < 16; word++)
            {
                // 最后一块按 BLAKE3 的规则补零到 64 字节：一个不足 4 字节的消息词仍要按小端装入。
                uint value = 0;
                for (var b = 0; b < 4; b++)
                {
                    var index = start + word * 4 + b;
                    if (index < input.Length) value |= (uint)input[index] << (8 * b);
                }
                block[word] = value;
            }

            var last = blockIndex == blockCount - 1;
            var flags = (blockIndex == 0 ? ChunkStart : 0u) | (last ? ChunkEnd : 0u) | (last ? Root : 0u);
            Compress(cv, block, (uint)blockLen, flags, state);
            state[..8].CopyTo(cv);
        }

        var output = new byte[32];
        for (var word = 0; word < 8; word++)
            BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(word * 4, 4), cv[word]);
        return output;
    }

    /// <summary>前 8 位小写十六进制（Grok 的 workspace 目录后缀）。</summary>
    public static string Hex8(ReadOnlySpan<byte> input) => Convert.ToHexStringLower(Hash(input))[..8];

    private static void Compress(ReadOnlySpan<uint> cv, ReadOnlySpan<uint> block, uint blockLen, uint flags,
        Span<uint> output)
    {
        Span<uint> v = stackalloc uint[16];
        cv.CopyTo(v);
        v[8] = IV[0];
        v[9] = IV[1];
        v[10] = IV[2];
        v[11] = IV[3];
        v[12] = 0; // chunk counter 低 32 位：单 chunk 恒为 0
        v[13] = 0; // chunk counter 高 32 位
        v[14] = blockLen;
        v[15] = flags;

        Span<uint> m = stackalloc uint[16];
        block.CopyTo(m);
        Span<uint> permuted = stackalloc uint[16];
        for (var round = 0; round < 7; round++)
        {
            G(v, 0, 4, 8, 12, m[0], m[1]);
            G(v, 1, 5, 9, 13, m[2], m[3]);
            G(v, 2, 6, 10, 14, m[4], m[5]);
            G(v, 3, 7, 11, 15, m[6], m[7]);
            G(v, 0, 5, 10, 15, m[8], m[9]);
            G(v, 1, 6, 11, 12, m[10], m[11]);
            G(v, 2, 7, 8, 13, m[12], m[13]);
            G(v, 3, 4, 9, 14, m[14], m[15]);
            if (round == 6) break;
            for (var i = 0; i < 16; i++) permuted[i] = m[MessagePermutation[i]];
            permuted.CopyTo(m);
        }

        for (var i = 0; i < 8; i++)
        {
            v[i] ^= v[i + 8];
            v[i + 8] ^= cv[i];
        }
        v.CopyTo(output);
    }

    private static void G(Span<uint> v, int a, int b, int c, int d, uint mx, uint my)
    {
        v[a] = v[a] + v[b] + mx;
        v[d] = System.Numerics.BitOperations.RotateRight(v[d] ^ v[a], 16);
        v[c] += v[d];
        v[b] = System.Numerics.BitOperations.RotateRight(v[b] ^ v[c], 12);
        v[a] = v[a] + v[b] + my;
        v[d] = System.Numerics.BitOperations.RotateRight(v[d] ^ v[a], 8);
        v[c] += v[d];
        v[b] = System.Numerics.BitOperations.RotateRight(v[b] ^ v[c], 7);
    }
}

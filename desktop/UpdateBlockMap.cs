using System.IO;
using System.Security.Cryptography;

namespace ForeverSync;

internal sealed record UpdateBlock(int Length, string Sha256);

internal sealed record UpdateBlockMap(int Format, long Size, string Sha256, List<UpdateBlock> Blocks)
{
    internal const string AssetName = "ForeverSync.blocks.json";
    const int MinBlock = 32 * 1024;
    const int MaxBlock = 512 * 1024;
    static readonly uint[] Gear = MakeGearTable();

    static uint[] MakeGearTable()
    {
        uint state = 0x92D68CA2;
        var table = new uint[256];
        for (int i = 0; i < table.Length; i++)
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            table[i] = state;
        }
        return table;
    }

    // Content-defined boundaries let the updater reuse bytes even if a preceding
    // DLL changes size and shifts all subsequent data in the single-file bundle.
    internal static UpdateBlockMap Scan(Stream file, CancellationToken token = default)
    {
        using var whole = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var block = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var blocks = new List<UpdateBlock>();
        var buffer = new byte[65536];
        uint rolling = 0;
        int length = 0;
        long size = 0;
        int read;
        while ((read = file.Read(buffer)) > 0)
        {
            token.ThrowIfCancellationRequested();
            whole.AppendData(buffer, 0, read);
            size += read;
            int start = 0;
            for (int i = 0; i < read; i++)
            {
                rolling = unchecked((rolling << 1) + Gear[buffer[i]]);
                length++;
                if (length < MinBlock || (length < MaxBlock && (rolling & 0x1ffff) != 0)) continue;
                block.AppendData(buffer, start, i + 1 - start);
                blocks.Add(new(length, Convert.ToHexStringLower(block.GetHashAndReset())));
                start = i + 1;
                length = 0;
                rolling = 0;
            }
            block.AppendData(buffer, start, read - start);
        }
        if (length > 0) blocks.Add(new(length, Convert.ToHexStringLower(block.GetHashAndReset())));
        return new(1, size, Convert.ToHexStringLower(whole.GetHashAndReset()), blocks);
    }

    internal void Validate(long size, string hash)
    {
        if (Format != 1 || Size != size || !string.Equals(Sha256, hash, StringComparison.OrdinalIgnoreCase) ||
            Blocks is not { Count: > 0 } || Blocks.Count > size / MinBlock + 1 ||
            Blocks.Any(b => b == null || b.Length is <= 0 or > MaxBlock || b.Sha256?.Length != 64 || !b.Sha256.All(Uri.IsHexDigit)) ||
            Blocks.Sum(b => (long)b.Length) != size)
            throw new InvalidDataException("The update block map does not match the published executable.");
    }
}

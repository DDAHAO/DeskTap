using System.Buffers.Binary;

namespace DeskTap.Core.Interop;

/// <summary>
/// 从 ICO 容器中取出单个图标资源位（RT_ICON 内容），供 CreateIconFromResourceEx 使用。
/// 该 API 只接受一个图标的位数据（PNG 流或 DIB），不认 ICO 目录头；
/// 把整个 .ico 文件（含 ICONDIR / ICONDIRENTRY）传进去会返回 NULL，托盘表现为空白图标。
/// </summary>
public static class IcoImage
{
    public readonly record struct Entry(int Width, int Height, byte[] Bits);

    private const int DirectoryEntrySize = 16;

    /// <summary>按目标边长挑最接近的一档（同距离取较大者）；返回 false = 不是可用 ICO。</summary>
    public static bool TryPick(ReadOnlySpan<byte> ico, int desiredSize, out Entry entry)
    {
        entry = default;
        if (ico.Length < 6) return false;
        if (BinaryPrimitives.ReadUInt16LittleEndian(ico) != 0) return false;        // reserved 必须为 0
        if (BinaryPrimitives.ReadUInt16LittleEndian(ico[2..]) != 1) return false;   // type = 1 (icon)
        var count = BinaryPrimitives.ReadUInt16LittleEndian(ico[4..]);
        if (count is 0 or > 64) return false;
        var directoryEnd = 6 + count * DirectoryEntrySize;
        if (ico.Length < directoryEnd) return false;

        Entry? best = null;
        var bestDistance = int.MaxValue;
        for (var i = 0; i < count; i++)
        {
            var dir = ico.Slice(6 + i * DirectoryEntrySize, DirectoryEntrySize);
            var width = dir[0] == 0 ? 256 : dir[0];
            var height = dir[1] == 0 ? 256 : dir[1];
            var bytesInRes = BinaryPrimitives.ReadUInt32LittleEndian(dir[8..]);
            var imageOffset = BinaryPrimitives.ReadUInt32LittleEndian(dir[12..]);
            // 目录项越界 / 指向目录内部时跳过，不让坏条目拖垮整份 ICO
            if (bytesInRes == 0 || imageOffset < (uint)directoryEnd || imageOffset > (uint)ico.Length) continue;
            if (bytesInRes > (uint)(ico.Length - (int)imageOffset)) continue;
            var bits = ico.Slice((int)imageOffset, (int)bytesInRes);
            if (!IsIconBits(bits)) continue;

            var edge = Math.Max(width, height);
            var distance = Math.Abs(edge - desiredSize);
            if (best is null || distance < bestDistance ||
                (distance == bestDistance && edge > Math.Max(best.Value.Width, best.Value.Height)))
            {
                best = new Entry(width, height, bits.ToArray());
                bestDistance = distance;
            }
        }

        if (best is null) return false;
        entry = best.Value;
        return true;
    }

    /// <summary>合法资源位 = 内嵌 PNG（Vista+）或以 BITMAPINFOHEADER 开头的 DIB。</summary>
    private static bool IsIconBits(ReadOnlySpan<byte> bits)
    {
        if (bits.Length >= 8 && bits[0] == 0x89 &&
            bits[1] == (byte)'P' && bits[2] == (byte)'N' && bits[3] == (byte)'G')
            return true;
        if (bits.Length < 4) return false;
        var headerSize = BinaryPrimitives.ReadUInt32LittleEndian(bits);
        return headerSize is 40 or 52 or 56 or 108 or 124;
    }
}

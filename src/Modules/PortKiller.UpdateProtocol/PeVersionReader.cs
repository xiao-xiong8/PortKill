using System.Buffers.Binary;

namespace PortKiller.Updates;

/// <summary>纯托管读取 Windows PE VERSIONINFO 资源，不依赖平台 API。</summary>
internal static class PeVersionReader
{
    private const uint ResourceVersionType = 16, FixedFileInfoSignature = 0xFEEF04BD;
    private readonly record struct Section(uint VirtualAddress, uint MappedSize, uint RawOffset, uint RawSize);

    public static string? ReadFileVersion(Stream input)
    {
        if (!input.CanSeek) throw new InvalidDataException("PE 输入流必须可定位。");
        long length = input.Length;
        if (length < 128 || length > 512L * 1024 * 1024) throw new InvalidDataException("EXE 大小不合法。");
        uint peOffset = ReadUInt32(input, 0x3c);
        if (peOffset > length - 24 || ReadUInt16(input, 0) != 0x5a4d || ReadUInt32(input, peOffset) != 0x00004550)
            throw new InvalidDataException("不是有效的 Windows PE 文件。");

        ushort sectionCount = ReadUInt16(input, peOffset + 6), optionalSize = ReadUInt16(input, peOffset + 20);
        long optionalOffset = peOffset + 24;
        if (sectionCount is 0 or > 96 || optionalSize < 96 || optionalOffset + optionalSize > length)
            throw new InvalidDataException("PE 头不完整。");
        int dirOffset = ReadUInt16(input, optionalOffset) switch { 0x10b => 96, 0x20b => 112, _ => throw new InvalidDataException("PE 类型不支持。") };
        if (optionalSize < dirOffset + 24) throw new InvalidDataException("PE 目录不完整。");
        uint resRva = ReadUInt32(input, optionalOffset + dirOffset + 16), resSize = ReadUInt32(input, optionalOffset + dirOffset + 20);
        if (resRva == 0 || resSize < 16) throw new InvalidDataException("PE 缺少版本资源。");

        long secOffset = optionalOffset + optionalSize;
        if (secOffset + sectionCount * 40L > length) throw new InvalidDataException("PE 节表不完整。");
        var sections = new Section[sectionCount];
        for (int i = 0; i < sections.Length; i++)
        {
            long cur = secOffset + i * 40L;
            uint vSize = ReadUInt32(input, cur + 8), vAddr = ReadUInt32(input, cur + 12);
            uint rSize = ReadUInt32(input, cur + 16), rOff = ReadUInt32(input, cur + 20);
            if (rOff > length || rSize > length - rOff) throw new InvalidDataException("PE 节超出文件范围。");
            sections[i] = new(vAddr, Math.Max(vSize, rSize), rOff, rSize);
        }

        long resOffset = MapRva(resRva, sections, length);
        var tree = new ResourceTree(input, resOffset, resSize);
        long dataEntry = tree.FindVersionData(0, 0);
        uint dataRva = tree.ReadUInt32(dataEntry), dataLength = tree.ReadUInt32(dataEntry + 4);
        if (dataLength == 0 || dataLength > 16 * 1024 * 1024) throw new InvalidDataException("版本资源大小不合法。");
        long dataOffset = MapRva(dataRva, sections, length);
        if (dataLength > length - dataOffset) throw new InvalidDataException("版本资源超出文件范围。");
        byte[] bytes = new byte[(int)dataLength];
        ReadExactly(input, dataOffset, bytes, "版本资源读取不完整。");
        return FindFixedFileVersion(bytes, 0, bytes.Length);
    }

    private static string? FindFixedFileVersion(byte[] bytes, int start, int limit)
    {
        if (start < 0 || start + 6 > limit) return null;
        ushort blockLen = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(start, 2));
        ushort valueLen = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(start + 2, 2));
        if (blockLen < 6 || start + blockLen > limit) return null;
        int cursor = start + 6, blockEnd = start + blockLen;
        while (cursor + 2 <= blockEnd)
        {
            ushort ch = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(cursor, 2));
            cursor += 2;
            if (ch == 0) break;
        }
        int valOff = Align4(cursor);
        if (valueLen >= 52 && valOff + 52 <= blockEnd && BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(valOff, 4)) == FixedFileInfoSignature)
        {
            uint majMin = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(valOff + 8, 4));
            uint bldRev = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(valOff + 12, 4));
            return $"{majMin >> 16}.{majMin & 0xffff}.{bldRev >> 16}.{bldRev & 0xffff}";
        }
        for (int childOff = Align4(valOff + valueLen); childOff + 6 <= blockEnd;)
        {
            ushort childLen = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(childOff, 2));
            if (childLen < 6 || childOff + childLen > blockEnd) break;
            if (FindFixedFileVersion(bytes, childOff, blockEnd) is { } found) return found;
            childOff = Align4(childOff + childLen);
        }
        return null;
    }

    private static int Align4(int value) => (value + 3) & ~3;

    private static long MapRva(uint rva, Section[] sections, long fileLength)
    {
        foreach (var s in sections)
        {
            if (rva < s.VirtualAddress || rva >= (ulong)s.VirtualAddress + s.MappedSize) continue;
            ulong off = (ulong)s.RawOffset + rva - s.VirtualAddress;
            if (off >= s.RawOffset && off < (ulong)s.RawOffset + s.RawSize && off < (ulong)fileLength) return (long)off;
        }
        throw new InvalidDataException("PE RVA 不在文件节范围内。");
    }

    private static ushort ReadUInt16(Stream input, long offset) { Span<byte> b = stackalloc byte[2]; ReadExactly(input, offset, b); return BinaryPrimitives.ReadUInt16LittleEndian(b); }
    private static uint ReadUInt32(Stream input, long offset) { Span<byte> b = stackalloc byte[4]; ReadExactly(input, offset, b); return BinaryPrimitives.ReadUInt32LittleEndian(b); }

    private static void ReadExactly(Stream input, long offset, Span<byte> bytes, string eofError = "PE 头读取不完整。")
    {
        if (offset < 0 || offset > input.Length - bytes.Length) throw new InvalidDataException("PE 读取越界。");
        input.Position = offset;
        for (int read = 0; read < bytes.Length;)
        {
            int count = input.Read(bytes[read..]);
            if (count == 0) throw new InvalidDataException(eofError);
            read += count;
        }
    }

    private sealed class ResourceTree(Stream input, long rootOffset, uint size)
    {
        private long End => checked(rootOffset + size);
        public uint ReadUInt32(long offset) { Span<byte> b = stackalloc byte[4]; Read(offset, b); return BinaryPrimitives.ReadUInt32LittleEndian(b); }
        private ushort ReadUInt16(long offset) { Span<byte> b = stackalloc byte[2]; Read(offset, b); return BinaryPrimitives.ReadUInt16LittleEndian(b); }

        public long FindVersionData(long relative, int level)
        {
            long dir = checked(rootOffset + relative);
            if (dir < rootOffset || dir + 16 > End) throw new InvalidDataException("PE 资源目录越界。");
            int count = checked(ReadUInt16(dir + 12) + ReadUInt16(dir + 14));
            long entries = dir + 16;
            if (entries + count * 8L > End) throw new InvalidDataException("PE 资源项越界。");
            for (int i = 0; i < count; i++)
            {
                long entry = entries + i * 8L;
                uint name = ReadUInt32(entry), target = ReadUInt32(entry + 4);
                if (level == 0 && (name & 0x7fffffff) != ResourceVersionType) continue;
                if ((target & 0x80000000) != 0) return FindVersionData(target & 0x7fffffff, level + 1);
                if (level >= 2)
                {
                    long data = checked(rootOffset + (target & 0x7fffffff));
                    if (data < rootOffset || data + 16 > End) throw new InvalidDataException("PE 资源数据越界。");
                    return data;
                }
            }
            throw new InvalidDataException("PE 缺少 VERSIONINFO 资源。");
        }

        private void Read(long offset, Span<byte> bytes)
        {
            if (offset < rootOffset || offset > End - bytes.Length) throw new InvalidDataException("PE 资源读取越界。");
            ReadExactly(input, offset, bytes, "PE 资源读取不完整.");
        }
    }
}

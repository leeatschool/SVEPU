using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace SVEPU.Core.Services;

public sealed class IconInjectorService
{
    private static readonly byte[] PngSignature = { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };

    // .NET single-file bundle signature embedded in apphost/singlefilehost immediately after the 8-byte bundleHeaderOffset.
    private static readonly byte[] DotNetBundleSignature =
    {
        0x8b, 0x12, 0x02, 0xb9, 0x6a, 0x61, 0x20, 0x38,
        0x72, 0x7b, 0x93, 0x02, 0x14, 0xd7, 0xa0, 0x32,
        0x13, 0xf5, 0xb9, 0xe6, 0xef, 0xae, 0x33, 0x18,
        0xee, 0x3b, 0x2d, 0xce, 0x24, 0xb3, 0x6a, 0xae
    };

    public static byte[] CreateIcoFromImageFile(string imagePath)
    {
        var rawBytes = File.ReadAllBytes(imagePath);
        if (imagePath.EndsWith(".ico", StringComparison.OrdinalIgnoreCase) && IsValidIco(rawBytes))
        {
            return rawBytes;
        }

        return WrapPngBytesAsIco(rawBytes);
    }

    public static byte[] WrapPngBytesAsIco(byte[] pngBytes)
    {
        var (width, height) = ReadPngDimensions(pngBytes);
        byte icoWidth = width >= 256 || width <= 0 ? (byte)0 : (byte)width;
        byte icoHeight = height >= 256 || height <= 0 ? (byte)0 : (byte)height;

        using var ms = new MemoryStream(22 + pngBytes.Length);
        using var bw = new BinaryWriter(ms);

        // ICONDIR (6 bytes)
        bw.Write((ushort)0); // Reserved
        bw.Write((ushort)1); // Type: 1 = ICO
        bw.Write((ushort)1); // Count: 1 image

        // ICONDIRENTRY (16 bytes)
        bw.Write(icoWidth);
        bw.Write(icoHeight);
        bw.Write((byte)0);   // Color palette count
        bw.Write((byte)0);   // Reserved
        bw.Write((ushort)1); // Color planes
        bw.Write((ushort)32);// Bits per pixel
        bw.Write((uint)pngBytes.Length); // Size of image data
        bw.Write((uint)22);  // Offset of image data (6 + 16)

        bw.Write(pngBytes);
        bw.Flush();
        return ms.ToArray();
    }

    public static bool TryInjectIconIntoWindowsExe(string exePath, string iconImagePath)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ||
            !File.Exists(exePath) ||
            !File.Exists(iconImagePath))
        {
            return false;
        }

        try
        {
            var icoBytes = CreateIcoFromImageFile(iconImagePath);
            if (icoBytes.Length < 22)
            {
                return false;
            }

            byte width = icoBytes[6];
            byte height = icoBytes[7];
            byte colorCount = icoBytes[8];
            ushort planes = BinaryPrimitives.ReadUInt16LittleEndian(icoBytes.AsSpan(10, 2));
            ushort bitCount = BinaryPrimitives.ReadUInt16LittleEndian(icoBytes.AsSpan(12, 2));
            uint bytesInRes = BinaryPrimitives.ReadUInt32LittleEndian(icoBytes.AsSpan(14, 4));
            uint imageOffset = BinaryPrimitives.ReadUInt32LittleEndian(icoBytes.AsSpan(18, 4));

            if (bytesInRes == 0 ||
                bytesInRes > 10 * 1024 * 1024 ||
                (ulong)imageOffset + (ulong)bytesInRes > (ulong)icoBytes.Length)
            {
                return false;
            }

            var imagePayload = icoBytes.AsSpan((int)imageOffset, (int)bytesInRes).ToArray();

            // Build GRPICONDIR (6 + 14 = 20 bytes)
            var grpIconDir = new byte[20];
            BinaryPrimitives.WriteUInt16LittleEndian(grpIconDir.AsSpan(0, 2), 0); // Reserved
            BinaryPrimitives.WriteUInt16LittleEndian(grpIconDir.AsSpan(2, 2), 1); // Type = 1
            BinaryPrimitives.WriteUInt16LittleEndian(grpIconDir.AsSpan(4, 2), 1); // Count = 1
            grpIconDir[6] = width;
            grpIconDir[7] = height;
            grpIconDir[8] = colorCount;
            grpIconDir[9] = 0; // Reserved
            BinaryPrimitives.WriteUInt16LittleEndian(grpIconDir.AsSpan(10, 2), planes == 0 ? (ushort)1 : planes);
            BinaryPrimitives.WriteUInt16LittleEndian(grpIconDir.AsSpan(12, 2), bitCount == 0 ? (ushort)32 : bitCount);
            BinaryPrimitives.WriteUInt32LittleEndian(grpIconDir.AsSpan(14, 4), bytesInRes);
            BinaryPrimitives.WriteUInt16LittleEndian(grpIconDir.AsSpan(18, 2), 1); // Resource ID 1

            string tempExePath = exePath + ".icon_tmp_" + Guid.NewGuid().ToString("N");
            try
            {
                long originalFileLength;
                long peEndOffset;
                bool hasOverlay;
                long oldBundleHeaderOffset = 0;
                bool isDotNetSingleFileBundle = false;

                using (var srcStream = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    originalFileLength = srcStream.Length;
                    if (!TryGetPeEndOffset(srcStream, out peEndOffset))
                    {
                        return false;
                    }

                    hasOverlay = peEndOffset < originalFileLength;
                    if (hasOverlay)
                    {
                        if (peEndOffset > 128 * 1024 * 1024)
                        {
                            return false;
                        }

                        var peHeaderAndSections = new byte[peEndOffset];
                        srcStream.Position = 0;
                        srcStream.ReadExactly(peHeaderAndSections);

                        if (TryFindBundleHeaderOffset(peHeaderAndSections, out _, out oldBundleHeaderOffset) &&
                            oldBundleHeaderOffset >= peEndOffset &&
                            oldBundleHeaderOffset < originalFileLength)
                        {
                            isDotNetSingleFileBundle = true;
                        }
                        else
                        {
                            // Preserve unknown PE overlays (e.g., Authenticode signatures or custom archives) untouched.
                            return false;
                        }

                        // Copy only the PE portion to tempExePath so BeginUpdateResourceW operates cleanly on the PE image.
                        File.WriteAllBytes(tempExePath, peHeaderAndSections);
                    }
                    else
                    {
                        File.Copy(exePath, tempExePath, overwrite: true);
                    }
                }

                if (!UpdateIconResources(tempExePath, imagePayload, grpIconDir))
                {
                    return false;
                }

                if (isDotNetSingleFileBundle)
                {
                    if (!ReattachDotNetSingleFileBundle(
                        exePath,
                        tempExePath,
                        peEndOffset,
                        originalFileLength,
                        oldBundleHeaderOffset))
                    {
                        return false;
                    }
                }

                File.Move(tempExePath, exePath, overwrite: true);
                return true;
            }
            finally
            {
                try
                {
                    if (File.Exists(tempExePath))
                    {
                        File.Delete(tempExePath);
                    }
                }
                catch
                {
                    // Ignore temp cleanup errors
                }
            }
        }
        catch
        {
            return false;
        }
    }

    private static bool UpdateIconResources(string targetExePath, byte[] imagePayload, byte[] grpIconDir)
    {
        IntPtr hUpdate = BeginUpdateResourceW(targetExePath, false);
        if (hUpdate == IntPtr.Zero)
        {
            return false;
        }

        const int RT_ICON = 3;
        const int RT_GROUP_ICON = 14;
        const ushort LANG_NEUTRAL = 0;

        bool ok = UpdateResourceW(hUpdate, (IntPtr)RT_ICON, (IntPtr)1, LANG_NEUTRAL, imagePayload, (uint)imagePayload.Length);
        // Update both ID 1 and ID 32512 (IDI_APPLICATION used by .NET apphost)
        ok = ok && UpdateResourceW(hUpdate, (IntPtr)RT_GROUP_ICON, (IntPtr)1, LANG_NEUTRAL, grpIconDir, (uint)grpIconDir.Length);
        ok = ok && UpdateResourceW(hUpdate, (IntPtr)RT_GROUP_ICON, (IntPtr)32512, LANG_NEUTRAL, grpIconDir, (uint)grpIconDir.Length);

        return EndUpdateResourceW(hUpdate, !ok) && ok;
    }

    internal static bool TryGetPeEndOffset(Stream stream, out long peEndOffset)
    {
        peEndOffset = 0;
        if (stream.Length < 0x40)
        {
            return false;
        }

        Span<byte> buf = stackalloc byte[64];
        stream.Position = 0;
        stream.ReadExactly(buf);

        if (buf[0] != (byte)'M' || buf[1] != (byte)'Z')
        {
            return false;
        }

        uint peHeaderOffset = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(0x3C, 4));
        if (peHeaderOffset + 24 > stream.Length)
        {
            return false;
        }

        Span<byte> coffHeader = stackalloc byte[24];
        stream.Position = peHeaderOffset;
        stream.ReadExactly(coffHeader);

        if (coffHeader[0] != (byte)'P' || coffHeader[1] != (byte)'E' || coffHeader[2] != 0 || coffHeader[3] != 0)
        {
            return false;
        }

        ushort numberOfSections = BinaryPrimitives.ReadUInt16LittleEndian(coffHeader.Slice(6, 2));
        ushort sizeOfOptionalHeader = BinaryPrimitives.ReadUInt16LittleEndian(coffHeader.Slice(20, 2));

        long sectionTableOffset = (long)peHeaderOffset + 24 + sizeOfOptionalHeader;
        long sectionTableEnd = sectionTableOffset + (long)numberOfSections * 40;
        if (numberOfSections == 0 || sectionTableEnd > stream.Length)
        {
            return false;
        }

        long maxEnd = sectionTableEnd;
        Span<byte> sectionHeader = stackalloc byte[40];
        stream.Position = sectionTableOffset;
        for (int i = 0; i < numberOfSections; i++)
        {
            stream.ReadExactly(sectionHeader);
            uint sizeOfRawData = BinaryPrimitives.ReadUInt32LittleEndian(sectionHeader.Slice(16, 4));
            uint pointerToRawData = BinaryPrimitives.ReadUInt32LittleEndian(sectionHeader.Slice(20, 4));
            if (sizeOfRawData > 0)
            {
                long end = (long)pointerToRawData + sizeOfRawData;
                if (end > maxEnd)
                {
                    maxEnd = end;
                }
            }
        }

        if (maxEnd <= 0 || maxEnd > stream.Length)
        {
            return false;
        }

        peEndOffset = maxEnd;
        return true;
    }

    internal static bool TryFindBundleHeaderOffset(byte[] peBytes, out int offsetFieldPosition, out long bundleHeaderOffset)
    {
        offsetFieldPosition = -1;
        bundleHeaderOffset = 0;

        int sigPos = peBytes.AsSpan().IndexOf(DotNetBundleSignature);
        if (sigPos < 8)
        {
            return false;
        }

        offsetFieldPosition = sigPos - 8;
        bundleHeaderOffset = BinaryPrimitives.ReadInt64LittleEndian(peBytes.AsSpan(offsetFieldPosition, 8));
        return bundleHeaderOffset > 0;
    }

    private static bool ReattachDotNetSingleFileBundle(
        string originalExePath,
        string updatedPePath,
        long oldPeEndOffset,
        long originalFileLength,
        long oldBundleHeaderOffset)
    {
        var updatedPeBytes = File.ReadAllBytes(updatedPePath);
        if (!TryFindBundleHeaderOffset(updatedPeBytes, out int newOffsetFieldPos, out long foundOldOffset) ||
            foundOldOffset != oldBundleHeaderOffset)
        {
            return false;
        }

        // Preserve 4096-byte page alignment for memory-mapped assemblies inside the bundle.
        const long Alignment = 4096;
        long minOverlayStart = updatedPeBytes.Length;
        long rem = (minOverlayStart - oldPeEndOffset) % Alignment;
        if (rem < 0)
        {
            rem += Alignment;
        }
        long padding = rem == 0 ? 0 : Alignment - rem;
        long newOverlayStart = minOverlayStart + padding;
        long delta = newOverlayStart - oldPeEndOffset;

        long newBundleHeaderOffset = oldBundleHeaderOffset + delta;
        BinaryPrimitives.WriteInt64LittleEndian(updatedPeBytes.AsSpan(newOffsetFieldPos, 8), newBundleHeaderOffset);

        using var outStream = new FileStream(updatedPePath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        outStream.Write(updatedPeBytes, 0, updatedPeBytes.Length);

        if (padding > 0)
        {
            outStream.Write(new byte[padding], 0, (int)padding);
        }

        using (var origStream = new FileStream(originalExePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            origStream.Position = oldPeEndOffset;
            origStream.CopyTo(outStream);
        }

        if (!TryRelocateBundleManifest(outStream, newBundleHeaderOffset, delta, oldPeEndOffset, originalFileLength))
        {
            return false;
        }

        outStream.Flush();
        return true;
    }

    internal static bool TryRelocateBundleManifest(
        Stream stream,
        long bundleHeaderOffset,
        long delta,
        long oldMinOffset,
        long oldMaxOffset)
    {
        if (bundleHeaderOffset < 0 || bundleHeaderOffset >= stream.Length)
        {
            return false;
        }

        stream.Position = bundleHeaderOffset;
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);

        if (stream.Position + 12 > stream.Length)
        {
            return false;
        }

        uint majorVersion = reader.ReadUInt32();
        uint minorVersion = reader.ReadUInt32();
        int fileCount = reader.ReadInt32();

        if (majorVersion is not (1 or 2 or 6) || minorVersion != 0 || fileCount < 0 || fileCount > 100_000)
        {
            return false;
        }

        // Skip bundleId (7-bit length-prefixed UTF-8 string)
        if (!TrySkipLengthPrefixedString(stream))
        {
            return false;
        }

        if (majorVersion >= 2)
        {
            // depsJsonLocation (offset, size), runtimeConfigJsonLocation (offset, size), flags
            if (stream.Position + 40 > stream.Length)
            {
                return false;
            }

            if (!TryPatchOptionalOffset(stream, delta, oldMinOffset, oldMaxOffset))
            {
                return false;
            }
            stream.Position += 8; // depsJsonSize

            if (!TryPatchOptionalOffset(stream, delta, oldMinOffset, oldMaxOffset))
            {
                return false;
            }
            stream.Position += 8; // runtimeConfigJsonSize
            stream.Position += 8; // flags
        }

        for (int i = 0; i < fileCount; i++)
        {
            int fixedEntrySize = majorVersion >= 6 ? 25 : 17; // offset(8) + size(8) + [compressedSize(8)] + type(1)
            if (stream.Position + fixedEntrySize > stream.Length)
            {
                return false;
            }

            if (!TryPatchRequiredOffset(stream, delta, oldMinOffset, oldMaxOffset))
            {
                return false;
            }

            stream.Position += majorVersion >= 6 ? 17 : 9; // size(8) + [compressedSize(8)] + type(1)

            if (!TrySkipLengthPrefixedString(stream))
            {
                return false;
            }
        }

        return true;
    }

    private static bool TryPatchOptionalOffset(Stream stream, long delta, long oldMinOffset, long oldMaxOffset)
    {
        long pos = stream.Position;
        Span<byte> buf = stackalloc byte[8];
        stream.ReadExactly(buf);
        long oldOffset = BinaryPrimitives.ReadInt64LittleEndian(buf);
        if (oldOffset == 0)
        {
            return true;
        }

        if (oldOffset < oldMinOffset || oldOffset >= oldMaxOffset)
        {
            return false;
        }

        long newOffset = oldOffset + delta;
        if (newOffset < 0 || newOffset >= stream.Length)
        {
            return false;
        }

        BinaryPrimitives.WriteInt64LittleEndian(buf, newOffset);
        stream.Position = pos;
        stream.Write(buf);
        return true;
    }

    private static bool TryPatchRequiredOffset(Stream stream, long delta, long oldMinOffset, long oldMaxOffset)
    {
        long pos = stream.Position;
        Span<byte> buf = stackalloc byte[8];
        stream.ReadExactly(buf);
        long oldOffset = BinaryPrimitives.ReadInt64LittleEndian(buf);
        if (oldOffset < oldMinOffset || oldOffset >= oldMaxOffset)
        {
            return false;
        }

        long newOffset = oldOffset + delta;
        if (newOffset < 0 || newOffset >= stream.Length)
        {
            return false;
        }

        BinaryPrimitives.WriteInt64LittleEndian(buf, newOffset);
        stream.Position = pos;
        stream.Write(buf);
        return true;
    }

    private static bool TrySkipLengthPrefixedString(Stream stream)
    {
        int length = 0;
        int shift = 0;
        for (int i = 0; i < 5; i++)
        {
            int b = stream.ReadByte();
            if (b < 0)
            {
                return false;
            }

            length |= (b & 0x7F) << shift;
            if ((b & 0x80) == 0)
            {
                if (length < 0 || stream.Position + length > stream.Length)
                {
                    return false;
                }

                stream.Position += length;
                return true;
            }
            shift += 7;
        }

        return false;
    }

    private static (int Width, int Height) ReadPngDimensions(byte[] bytes)
    {
        if (bytes.Length >= 24 && bytes.AsSpan(0, 8).SequenceEqual(PngSignature))
        {
            int width = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4));
            int height = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4));
            return (width, height);
        }
        return (64, 64);
    }

    private static bool IsValidIco(byte[] bytes)
    {
        if (bytes.Length < 22)
        {
            return false;
        }
        ushort reserved = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(0, 2));
        ushort type = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(2, 2));
        ushort count = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(4, 2));
        return reserved == 0 && type == 1 && count >= 1;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr BeginUpdateResourceW(string pFileName, [MarshalAs(UnmanagedType.Bool)] bool bDeleteExistingResources);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateResourceW(IntPtr hUpdate, IntPtr lpType, IntPtr lpName, ushort wLanguage, byte[] lpData, uint cbData);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EndUpdateResourceW(IntPtr hUpdate, [MarshalAs(UnmanagedType.Bool)] bool fDiscard);
}

using CodeWalker.GameFiles;
using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;

namespace CodeWalker.RpfExplorer.WpfPrototype
{
    internal sealed record RpfPreviewResource(byte[] Data, uint SystemFlags, uint GraphicsFlags, long PackedSize)
    {
        internal static RpfPreviewResource FromPacked(byte[] data)
        {
            var packedSize = data.LongLength;
            if (data.Length < 16 || BinaryPrimitives.ReadUInt32LittleEndian(data) != 0x37435352)
                return new RpfPreviewResource(data, 0, 0, packedSize);
            var entry = RpfFile.CreateResourceFileEntry(ref data, 0);
            return new RpfPreviewResource(ResourceBuilder.Decompress(data), entry.SystemFlags, entry.GraphicsFlags, packedSize);
        }

        internal RpfResourceFileEntry CreateEntry(string path)
        {
            var name = Path.GetFileName(path);
            var lower = name.ToLowerInvariant();
            return new RpfResourceFileEntry
            {
                SystemFlags = SystemFlags,
                GraphicsFlags = GraphicsFlags,
                Name = name,
                NameLower = lower,
                Path = path,
                NameHash = JenkHash.GenHash(lower),
                ShortNameHash = JenkHash.GenHash(Path.GetFileNameWithoutExtension(lower) ?? lower)
            };
        }

        internal byte[] HashContents()
        {
            Span<byte> flags = stackalloc byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(flags, SystemFlags);
            BinaryPrimitives.WriteUInt32LittleEndian(flags[4..], GraphicsFlags);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(flags);
            hash.AppendData(Data);
            return hash.GetHashAndReset();
        }
    }
}

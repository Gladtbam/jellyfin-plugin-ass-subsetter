using System.Buffers.Binary;
using System.Text;

namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;

/// <summary>
/// Writes a resource fork as Rez lays one out, the way a Mac font suitcase is kept as a file: a 16-byte header, the
/// resource data, from offset 256 unless given another, then the map with a copy of the header, the type list and the reference lists.
/// </summary>
internal static class MacSuitcaseBuilder
{
    internal const int DefaultDataOffset = 256;
    internal const int MapHeaderLength = 28;

    /// <summary>Builds a resource fork holding the resources in the order given, grouped by type.</summary>
    /// <param name="resources">Each resource's four-character type, ID and bytes.</param>
    /// <returns>The resource fork.</returns>
    internal static byte[] Build(params (string Type, short Id, byte[] Data)[] resources) => Build(DefaultDataOffset, resources);

    /// <summary>Builds a resource fork whose resource data starts at the offset given.</summary>
    /// <param name="dataOffset">The offset of the resource data, at least 16.</param>
    /// <param name="resources">Each resource's four-character type, ID and bytes.</param>
    /// <returns>The resource fork.</returns>
    internal static byte[] Build(int dataOffset, params (string Type, short Id, byte[] Data)[] resources)
    {
        var types = resources.Select(resource => resource.Type).Distinct(StringComparer.Ordinal).ToArray();
        var dataLength = resources.Sum(resource => 4 + resource.Data.Length);
        var typeListLength = 2 + (types.Length * 8);
        var mapLength = MapHeaderLength + typeListLength + (resources.Length * 12);
        var mapOffset = dataOffset + dataLength;
        var fork = new byte[mapOffset + mapLength];
        BinaryPrimitives.WriteUInt32BigEndian(fork, (uint)dataOffset);
        BinaryPrimitives.WriteUInt32BigEndian(fork.AsSpan(4), (uint)mapOffset);
        BinaryPrimitives.WriteUInt32BigEndian(fork.AsSpan(8), (uint)dataLength);
        BinaryPrimitives.WriteUInt32BigEndian(fork.AsSpan(12), (uint)mapLength);
        fork.AsSpan(0, 16).CopyTo(fork.AsSpan(mapOffset));

        // The type list follows the map header and the name list, empty here, follows the reference lists.
        BinaryPrimitives.WriteUInt16BigEndian(fork.AsSpan(mapOffset + 24), MapHeaderLength);
        BinaryPrimitives.WriteUInt16BigEndian(fork.AsSpan(mapOffset + 26), (ushort)mapLength);
        var typeList = mapOffset + MapHeaderLength;
        BinaryPrimitives.WriteInt16BigEndian(fork.AsSpan(typeList), (short)(types.Length - 1));
        var references = typeList + typeListLength;
        var resourceOffset = 0;
        var offsets = new Dictionary<int, int>();
        for (var index = 0; index < resources.Length; index++)
        {
            offsets[index] = resourceOffset;
            BinaryPrimitives.WriteInt32BigEndian(fork.AsSpan(dataOffset + resourceOffset), resources[index].Data.Length);
            resources[index].Data.CopyTo(fork, dataOffset + resourceOffset + 4);
            resourceOffset += 4 + resources[index].Data.Length;
        }

        for (var type = 0; type < types.Length; type++)
        {
            var members = Enumerable.Range(0, resources.Length).Where(index => resources[index].Type == types[type]).ToArray();
            var entry = typeList + 2 + (type * 8);
            Encoding.ASCII.GetBytes(types[type], fork.AsSpan(entry, 4));
            BinaryPrimitives.WriteInt16BigEndian(fork.AsSpan(entry + 4), (short)(members.Length - 1));
            BinaryPrimitives.WriteUInt16BigEndian(fork.AsSpan(entry + 6), (ushort)(references - typeList));
            foreach (var member in members)
            {
                BinaryPrimitives.WriteInt16BigEndian(fork.AsSpan(references), resources[member].Id);
                BinaryPrimitives.WriteInt16BigEndian(fork.AsSpan(references + 2), -1);
                BinaryPrimitives.WriteInt32BigEndian(fork.AsSpan(references + 4), offsets[member]);
                references += 12;
            }
        }

        return fork;
    }

    /// <summary>Finds the reference record of the first resource of a type.</summary>
    /// <param name="fork">A resource fork this builder wrote.</param>
    /// <param name="type">The resource type.</param>
    /// <returns>The record's offset in the fork.</returns>
    internal static int Reference(byte[] fork, string type)
    {
        var typeList = BinaryPrimitives.ReadInt32BigEndian(fork.AsSpan(4)) + MapHeaderLength;
        for (var entry = typeList + 2; ; entry += 8)
        {
            if (Encoding.ASCII.GetString(fork, entry, 4) == type)
            {
                return typeList + BinaryPrimitives.ReadUInt16BigEndian(fork.AsSpan(entry + 6));
            }
        }
    }
}

using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.AssSubsetter.Fonts.Domain;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

/// <summary>Limits the name records an inventory Face keeps to those read from the inventory.</summary>
/// <remarks>
/// Runtime lookup reads the family names 1, 16 and 21; duplicate comparison also reads the style names 2, 17 and 22,
/// the full name 4 and the PostScript name 6; the naming fields read 1, 2, 4, 6, 8, 16 and 17. Every language and
/// platform of those is kept. The copyright, license, description and other text, and the names from 256 up, which
/// the named instances already carry resolved, are not kept: analysis reads every name from the font file itself.
/// </remarks>
internal static class InventoryNameRecords
{
    /// <summary>Whether the inventory keeps records of a name ID.</summary>
    /// <param name="nameId">The OpenType name ID.</param>
    /// <returns>Whether records with this ID are kept.</returns>
    internal static bool IsKept(ushort nameId) => nameId is 1 or 2 or 4 or 6 or 8 or 16 or 17 or 21 or 22;

    /// <summary>Removes the records the inventory does not keep from every Face of a file.</summary>
    /// <param name="file">The file record.</param>
    /// <returns>The same record when it holds nothing to remove; otherwise a copy in which only the Faces that held such records are copied.</returns>
    internal static FontFileRecord Trim(FontFileRecord file)
        => file.Faces.All(IsTrimmed) ? file : file with { Faces = [.. file.Faces.Select(face => IsTrimmed(face) ? face : face with { NameRecords = Trim(face.NameRecords) })] };

    /// <summary>Removes the records the inventory does not keep, preserving the order of the rest.</summary>
    /// <param name="records">The records read from the name table.</param>
    /// <returns>The records the inventory keeps.</returns>
    internal static IReadOnlyList<OpenTypeNameRecord> Trim(IReadOnlyList<OpenTypeNameRecord> records)
        => [.. records.Where(record => IsKept(record.NameId))];

    // A Face the inspector accepted keeps at least the record its family name came from (16, 1 or 4), so trimming
    // never leaves it without name records, which would keep it from being reused.
    private static bool IsTrimmed(FontFaceRecord face) => face.NameRecords.All(record => IsKept(record.NameId));
}

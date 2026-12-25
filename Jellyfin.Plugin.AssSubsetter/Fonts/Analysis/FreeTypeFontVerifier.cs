using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;
using Jellyfin.Plugin.AssSubsetter.Native;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

/// <summary>Opens the exact font Face and checks one Unicode mapping through FreeType when it is installed.</summary>
internal static class FreeTypeFontVerifier
{
    internal static FontVerificationStatus Verify(byte[] data, int faceIndex, InspectedFontFace inspected)
    {
        if (!FreeTypeNative.IsAvailable)
        {
            return FontVerificationStatus.Unknown;
        }

        foreach (var mapping in inspected.UnicodeMappings)
        {
            if (mapping.Value != 0)
            {
                return FreeTypeNative.GlyphOf(data, faceIndex, mapping.Key) == mapping.Value
                    ? FontVerificationStatus.Passed
                    : FontVerificationStatus.Failed;
            }
        }

        return FontVerificationStatus.Failed;
    }
}

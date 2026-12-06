using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Jellyfin.Plugin.AssSubsetter.Native;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Analysis;

/// <summary>Reads what HarfBuzz itself loads from a face's layout tables after its sanitizer has run.</summary>
internal static partial class HarfBuzzLayoutProbe
{
    private const string LibName = HarfBuzzSharpLoader.LibraryName;
    private const uint GsubTag = 0x47535542;
    private const uint GposTag = 0x47504F53;

    /// <summary>Reads the GSUB and GPOS lookup counts and whether GDEF glyph classes survive HarfBuzz's sanitizer.</summary>
    /// <param name="data">The complete font file.</param>
    /// <param name="faceIndex">The face index inside the file.</param>
    /// <returns>The loaded layout, or <see langword="null"/> when HarfBuzz is unavailable.</returns>
    internal static HarfBuzzLayoutSnapshot? Read(byte[] data, int faceIndex)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length == 0 || faceIndex < 0)
        {
            return null;
        }

        var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
        var blob = nint.Zero;
        var face = nint.Zero;
        try
        {
            // codeql[cs/call-to-unmanaged-code] Justification: Native API call.
            blob = HbBlobCreate(pin.AddrOfPinnedObject(), (uint)data.Length, 1, nint.Zero, nint.Zero);

            // codeql[cs/call-to-unmanaged-code] Justification: Native API call.
            face = blob == nint.Zero ? nint.Zero : HbFaceCreate(blob, (uint)faceIndex);
            if (face == nint.Zero)
            {
                return null;
            }

            // codeql[cs/call-to-unmanaged-code] Justification: Native API calls.
            return new HarfBuzzLayoutSnapshot(
                (int)HbLookupCount(face, GsubTag),
                (int)HbLookupCount(face, GposTag),
                HbHasGlyphClasses(face) != 0);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return null;
        }
        finally
        {
            if (face != nint.Zero)
            {
                // codeql[cs/call-to-unmanaged-code] Justification: Native API call.
                HbFaceDestroy(face);
            }

            if (blob != nint.Zero)
            {
                // codeql[cs/call-to-unmanaged-code] Justification: Native API call.
                HbBlobDestroy(blob);
            }

            pin.Free();
        }
    }

    // codeql[cs/unmanaged-code] Justification: Required for HarfBuzz native interop.
    [LibraryImport(LibName, EntryPoint = "hb_blob_create")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial nint HbBlobCreate(nint data, uint length, int memoryMode, nint userData, nint destroy);

    // codeql[cs/unmanaged-code] Justification: Required for HarfBuzz native interop.
    [LibraryImport(LibName, EntryPoint = "hb_blob_destroy")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial void HbBlobDestroy(nint blob);

    // codeql[cs/unmanaged-code] Justification: Required for HarfBuzz native interop.
    [LibraryImport(LibName, EntryPoint = "hb_face_create")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial nint HbFaceCreate(nint blob, uint index);

    // codeql[cs/unmanaged-code] Justification: Required for HarfBuzz native interop.
    [LibraryImport(LibName, EntryPoint = "hb_face_destroy")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial void HbFaceDestroy(nint face);

    // codeql[cs/unmanaged-code] Justification: Required for HarfBuzz native interop.
    [LibraryImport(LibName, EntryPoint = "hb_ot_layout_table_get_lookup_count")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial uint HbLookupCount(nint face, uint tableTag);

    // codeql[cs/unmanaged-code] Justification: Required for HarfBuzz native interop.
    [LibraryImport(LibName, EntryPoint = "hb_ot_layout_has_glyph_classes")]
    [UnmanagedCallConv(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static partial int HbHasGlyphClasses(nint face);
}

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Api;

/// <summary>Describes a TTC/OTC collection file in a pair, whose other Faces share the file.</summary>
/// <param name="FileId">The persisted collection file identifier.</param>
/// <param name="FaceCount">The number of Faces in the file.</param>
/// <param name="OtherFaceCount">The number of the file's Faces outside the pair.</param>
public sealed record CollectionFaceImpactDto(long FileId, int FaceCount, int OtherFaceCount);

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

/// <summary>The stored form of a Face's details and the digest that identifies them.</summary>
/// <param name="Digest">The SHA-256 digest of every column value.</param>
/// <param name="NamesJson">The lookup names.</param>
/// <param name="AxesJson">The variation axes.</param>
/// <param name="InstancesJson">The named instances.</param>
/// <param name="NameRecordsJson">The name records.</param>
/// <param name="Coverage">The encoded coverage.</param>
internal sealed record EncodedFaceDetail(byte[] Digest, string NamesJson, string AxesJson, string InstancesJson, string NameRecordsJson, byte[] Coverage);

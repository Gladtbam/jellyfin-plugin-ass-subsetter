namespace Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

/// <summary>How a source file compares with the one its item recorded.</summary>
internal enum QuarantineSourceState
{
    /// <summary>The recorded file, unchanged.</summary>
    Unchanged,

    /// <summary>The recorded file, with other contents or another modification time.</summary>
    Changed,

    /// <summary>A missing, linked, protected or unreadable file, or another file at its path.</summary>
    Unsafe
}

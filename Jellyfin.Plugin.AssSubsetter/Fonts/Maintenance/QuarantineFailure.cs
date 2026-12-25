using System;
using System.ComponentModel;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance;

/// <summary>Describes the file errors of quarantine and restore.</summary>
internal static class QuarantineFailure
{
    // The prefix before the first colon is a stable code the configuration page translates.
    internal static string Describe(Exception exception, bool restore = false)
    {
        var code = (exception.InnerException as Win32Exception)?.NativeErrorCode;
        if (exception is UnauthorizedAccessException
            || (code.HasValue && (OperatingSystem.IsWindows() ? code.Value is 5 or 19 : code.Value is 1 or 13 or 30)))
        {
            return restore
                ? "restore-permission-denied: Jellyfin cannot write the font back to its folder or remove its quarantine copy; check write access to the original folder."
                : "permission-denied: Jellyfin cannot move or remove the source font; check write access to its parent directory.";
        }

        // ERROR_SHARING_VIOLATION and ERROR_LOCK_VIOLATION.
        if (OperatingSystem.IsWindows() && code is 32 or 33)
        {
            return restore
                ? "restore-file-in-use: another program has the font or its quarantine copy open; close it and restore again."
                : "file-in-use: another program has the source font open; close it and run quarantine again.";
        }

        return "io-failure: " + exception.Message;
    }
}

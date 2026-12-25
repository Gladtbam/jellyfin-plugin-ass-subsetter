using System;
using System.Text;
using Jellyfin.Plugin.AssSubsetter.Fonts.Inventory;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Maintenance.Naming;

internal static class FontNamingComponent
{
    internal static string Normalize(string value)
    {
        if (!FontNameText.IsNormalizable(value))
        {
            throw new NamingEvaluationException("invalid-unicode");
        }

        var normalized = value.Trim().Normalize(NormalizationForm.FormC);
        return IsSafe(normalized) ? normalized : FilenameSanitizer.Sanitize(normalized);
    }

    internal static bool IsSafe(string value)
        => !string.IsNullOrWhiteSpace(value) && value is not "." and not ".." && !value.EndsWith(' ') && !value.EndsWith('.')
            && !FilenameSanitizer.InvalidFilenameCharactersRegex().IsMatch(value)
            && !FilenameSanitizer.ReservedDeviceNameRegex().IsMatch(value.Split('.')[0]);
}

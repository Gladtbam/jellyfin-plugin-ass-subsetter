using System.Globalization;

namespace Jellyfin.Plugin.AssSubsetter.Fonts.Persistence;

/// <summary>
///     Names the retries of work that has one natural idempotency key. The first attempt uses that key itself; a later one
///     adds the identifier of the attempt it replaces, so a finished request never blocks the same work from running again.
/// </summary>
internal static class OperationAttemptKey
{
    /// <summary>Separates the key of the first attempt from the identifier of the replaced attempt.</summary>
    private const string Separator = ":attempt:";

    /// <summary>Gets the key of the attempt that follows another.</summary>
    /// <param name="baseKey">The key of the first attempt.</param>
    /// <param name="replacedRequestId">The identifier of the newest earlier attempt.</param>
    /// <returns>The key of the next attempt.</returns>
    internal static string Next(string baseKey, long replacedRequestId)
        => Prefix(baseKey) + replacedRequestId.ToString(CultureInfo.InvariantCulture);

    /// <summary>Gets the prefix shared by every retry key.</summary>
    /// <param name="baseKey">The key of the first attempt.</param>
    /// <returns>The retry key without its identifier.</returns>
    internal static string Prefix(string baseKey) => baseKey + Separator;
}

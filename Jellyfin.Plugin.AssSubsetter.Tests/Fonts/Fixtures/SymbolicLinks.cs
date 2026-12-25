namespace Jellyfin.Plugin.AssSubsetter.Tests.Fonts.Fixtures;

internal static class SymbolicLinks
{
    internal static void CreateOrSkip(string path, string target, bool directory)
    {
        try
        {
            if (directory)
            {
                Directory.CreateSymbolicLink(path, target);
            }
            else
            {
                File.CreateSymbolicLink(path, target);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Windows creates symbolic links only with Developer Mode or the privilege to.
            Assert.Skip("Symbolic links cannot be created here: " + exception.Message);
        }
    }
}

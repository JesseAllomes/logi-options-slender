namespace Slender.Engine.Config;

/// <summary>
/// File work tried again for a moment when Windows refuses it: antivirus, the indexer or a reader can hold a file briefly.
/// The waits are 10, 20, 30, 40 and 50 ms, so a file that stays held costs the caller 150 ms at most, then the error is thrown.
/// </summary>
internal static class RetryingFile
{
    private const int Attempts = 6;

    public static T Run<T>(Func<T> work, Action<int>? wait = null)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return work();
            }
            catch (Exception e) when (attempt < Attempts
                && e is IOException or UnauthorizedAccessException
                && e is not (FileNotFoundException or DirectoryNotFoundException))
            {
                (wait ?? Thread.Sleep)(10 * attempt);
            }
        }
    }

    /// <summary>
    /// Writes a temp file and moves it over <paramref name="path"/>, so the old file is whole until the new one is. On failure the
    /// old file stays, the temp file is removed where it can be, and the error is thrown.
    /// </summary>
    public static void Replace(string path, Action<string> write, Action<int>? wait = null)
    {
        string temp = $"{path}.{Environment.ProcessId}.tmp"; // the tray and Settings can save at the same time
        try
        {
            Run(() =>
            {
                write(temp);
                File.Move(temp, path, overwrite: true);
                return true;
            }, wait);
        }
        catch
        {
            try { File.Delete(temp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }

            throw;
        }
    }
}

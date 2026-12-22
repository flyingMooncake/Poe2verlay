using System.Text;

namespace Poe2Verlay;

/// <summary>
/// Writes a state file so a crash or power cut never leaves it empty or full of zeros: the text goes to a temp file,
/// is flushed to disk, then replaces the old file in one rename.
/// </summary>
internal static class AtomicFile
{
    public static void WriteAllText(string path, string text)
    {
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            var bytes = new UTF8Encoding(false).GetBytes(text);
            fs.Write(bytes);
            fs.Flush(true);
        }
        File.Move(tmp, path, true);
    }
}

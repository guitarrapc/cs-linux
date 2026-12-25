using System.Formats.Tar;

namespace CsLinux.Oci;

internal static class TarEntries
{
    /// <summary>
    /// The archive's next entry, null at its end. An archive that is damaged is an
    /// <see cref="InvalidDataException"/> whatever is wrong with it: .NET's reader has an
    /// <see cref="InvalidOperationException"/> for an extended header whose size it does not take.
    /// </summary>
    public static TarEntry? NextEntry(this TarReader archive, bool copyData = false)
    {
        try
        {
            return archive.GetNextEntry(copyData);
        }
        catch (InvalidOperationException e)
        {
            throw new InvalidDataException("oci: a damaged tar archive: " + e.Message, e);
        }
    }
}

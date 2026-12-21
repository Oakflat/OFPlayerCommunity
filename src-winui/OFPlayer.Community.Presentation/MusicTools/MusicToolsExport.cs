namespace OFPlayer.WinUI.Core.MusicTools;

public static class MusicToolsExport
{
    public static async Task WriteNewAsync(string destination, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
    {
        MusicToolsProtocol.ValidateLocalPath(destination);
        if (File.Exists(destination) || Directory.Exists(destination))
            throw new MusicToolsException("destination_exists", "Choose a new file name; an existing file will not be replaced.");
        var directory = Path.GetDirectoryName(destination)!;
        var temporary = Path.Combine(directory, $".ofplayer-music-tools-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: false);
        }
        finally
        {
            try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}

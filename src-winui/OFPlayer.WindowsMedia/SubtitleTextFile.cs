namespace OFPlayer.WindowsMedia;

public static class SubtitleTextFile
{
    public static async Task<byte[]> ReadAsync(string path, CancellationToken cancellation = default)
    {
        path = LocalMediaPath.Validate(path);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var length = stream.Length;
        if (length is <= 0 or > SubtitleTextEncoding.MaximumBytes)
            throw new InvalidDataException("字幕文件为空或超过 32 MB 大小限制。");

        var bytes = new byte[(int)length];
        await stream.ReadExactlyAsync(bytes, cancellation).ConfigureAwait(false);
        return bytes;
    }
}

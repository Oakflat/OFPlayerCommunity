using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OFPlayer.WinUI.Core.MusicTools;

public sealed record MusicToolRequest
{
    public int Version { get; init; } = 1;
    public string Id { get; init; } = Guid.NewGuid().ToString();
    public required string Tool { get; init; }
    public string Operation { get; init; } = "run";
    public string[] Paths { get; init; } = [];
    public string? Text { get; init; }
    public JsonElement Options { get; init; } = JsonSerializer.SerializeToElement(new { });
    public string? OutputPath { get; init; }
}

public sealed record MusicToolResult
{
    public string Summary { get; init; } = "";
    public string? Text { get; init; }
    public JsonElement Data { get; init; } = JsonSerializer.SerializeToElement(new { });
    public JsonElement[] Outputs { get; init; } = [];
    public string[] Warnings { get; init; } = [];
}

public sealed record MusicToolProgress(double? Fraction, string Phase);
public sealed record MusicToolCompletedItem(string Source, string Target);
public sealed record MusicToolEvent(string Type, MusicToolProgress? Progress = null, MusicToolResult? Result = null,
    string? ErrorCode = null, string? ErrorMessage = null, MusicToolCompletedItem[]? Completed = null);

public sealed class MusicToolsException(string code, string message, MusicToolCompletedItem[]? completed = null) : Exception(message)
{
    public string Code { get; } = code;
    public MusicToolCompletedItem[] Completed { get; } = completed ?? [];
}

public sealed class MusicToolsCancelledException(MusicToolCompletedItem[] completed, bool forceTerminated, CancellationToken token)
    : OperationCanceledException("Music tool cancelled.", token)
{
    public MusicToolCompletedItem[] Completed { get; } = completed;
    public bool ForceTerminated { get; } = forceTerminated;
}

public static class MusicToolsProtocol
{
    public const int MaximumLineBytes = 8 * 1024 * 1024;
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    public static readonly string[] Tools = ["lrc-offset", "lrc-validator", "lrc-to-srt", "srt-to-lrc",
        "audio-metadata-viewer", "filename-normalizer", "spectrum-viewer", "lossless-detector", "loudness-scanner",
        "cue-splitter", "audio-converter"];

    public static string SerializeRequest(MusicToolRequest request)
    {
        if (request.Version != 1 || !Guid.TryParse(request.Id, out _) ||
            (request.Tool != "capabilities" && !Tools.Contains(request.Tool, StringComparer.Ordinal)) ||
            request.Operation is not ("run" or "preview" or "apply" or "export") || request.Options.ValueKind != JsonValueKind.Object)
            throw new MusicToolsException("invalid_request", "Invalid music tool request.");
        foreach (var path in request.Paths)
            ValidateLocalPath(path);
        if (request.OutputPath is not null) ValidateLocalPath(request.OutputPath);
        var line = JsonSerializer.Serialize(request, JsonOptions);
        if (Encoding.UTF8.GetByteCount(line) > MaximumLineBytes)
            throw new MusicToolsException("input_too_large", "The input exceeds the music tools limit.");
        return line;
    }

    public static void ValidateLocalPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)
            || path.Contains('\0') || Uri.TryCreate(path, UriKind.Absolute, out var uri) && !uri.IsFile)
            throw new MusicToolsException("local_path_required", "Choose an absolute local file or folder.");
    }

    public static MusicToolEvent ParseEvent(string line, string expectedId)
    {
        try
        {
            using var document = JsonDocument.Parse(line, new JsonDocumentOptions { MaxDepth = 48 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.GetProperty("version").GetInt32() != 1 ||
                root.GetProperty("id").GetString() != expectedId)
                throw new MusicToolsException("protocol_error", "The music tools worker returned an unrelated event.");
            switch (root.GetProperty("type").GetString())
            {
                case "progress":
                    double? fraction = root.TryGetProperty("progress", out var progress) && progress.ValueKind != JsonValueKind.Null
                        ? progress.GetDouble() : null;
                    if (fraction is double value && (!double.IsFinite(value) || value < 0 || value > 1))
                        throw new MusicToolsException("protocol_error", "The music tools worker returned invalid progress.");
                    return new("progress", new(fraction, root.TryGetProperty("phase", out var phase) ? phase.GetString() ?? "" : ""));
                case "result":
                    var result = root.GetProperty("result").Deserialize<MusicToolResult>(JsonOptions)
                        ?? throw new JsonException("Missing result.");
                    if (result.Data.ValueKind != JsonValueKind.Object || result.Outputs is null || result.Warnings is null)
                        throw new JsonException("Malformed result.");
                    return new("result", Result: result);
                case "error":
                    var error = root.GetProperty("error");
                    return new("error", ErrorCode: error.GetProperty("code").GetString() ?? "tool_failed",
                        ErrorMessage: error.GetProperty("message").GetString() ?? "The music tool failed.",
                        Completed: error.TryGetProperty("completed", out var completed) && completed.ValueKind == JsonValueKind.Array
                            ? completed.Deserialize<MusicToolCompletedItem[]>(JsonOptions) ?? [] : []);
                default: throw new JsonException("Unknown event.");
            }
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new MusicToolsException("protocol_error", "The music tools worker returned an invalid response.");
        }
    }

    // A preview is an authority to apply only the exact input/options/output the user reviewed.
    public static string PreviewFingerprint(MusicToolRequest request)
    {
        var normalized = request with { Id = "", Operation = "preview" };
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(normalized, JsonOptions)));
    }
}
